using Borealis.Gpu.Memory;
using Borealis.Gpu.Vulkan;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// Moving device buffers and textures that aren't content out of memory blocks being drained
/// (<see cref="MemoryAllocator.Relocation"/>), in place: the handle, its bindless slots, its views and the persistent sets
/// that bind it stay; only the Vulkan buffer or image, its views and its memory change. Done in <see cref="BeginFrame"/>
/// once nothing records or is pending on the GPU: the bindless table and persistent sets can't be written while work that
/// may read them is.
/// </summary>
public sealed unsafe partial class Device
{
	// The gate: recording lists, persistent set writes, bindless additions, views and destruction hold it, so a move never
	// happens under them. Users count up; a move sets 'moving' and goes ahead only when no one is in
	int gateUsers, gateMoving, moverThread;

	// What a thread waiting at the gate blocks on once its short spin is over: a move waits for both queues to drain
	readonly object gateOpened = new();

	/// <summary>
	/// Enter the gate: false (and nothing to exit) on the thread doing a move, which uses the device itself. Waits while a
	/// move is going on: a short spin (most attempts meet a move that gives up at once), then blocked until it ends.
	/// </summary>
	internal bool EnterGate()
	{
		if ( Volatile.Read( ref moverThread ) == Environment.CurrentManagedThreadId ) return false;
		while ( true )
		{
			Interlocked.Increment( ref gateUsers );
			if ( Volatile.Read( ref gateMoving ) == 0 ) return true;
			Interlocked.Decrement( ref gateUsers );

			var spin = new SpinWait();
			while ( Volatile.Read( ref gateMoving ) != 0 && !spin.NextSpinWillYield ) spin.SpinOnce();
			if ( Volatile.Read( ref gateMoving ) == 0 ) continue;

			lock ( gateOpened )
			{
				// Bounded, as a backstop: the mover opens the gate under this lock
				while ( Volatile.Read( ref gateMoving ) != 0 ) Monitor.Wait( gateOpened, 50 );
			}
		}
	}

	internal void ExitGate() => Interlocked.Decrement( ref gateUsers );

	/// <summary>Lists and writes in the gate now, for the tests.</summary>
	internal int GateUsers => Volatile.Read( ref gateUsers );

	/// <summary>Close the gate for a move if no one is in it.</summary>
	internal bool TryBeginMove()
	{
		if ( Interlocked.CompareExchange( ref gateMoving, 1, 0 ) != 0 ) return false;
		if ( Volatile.Read( ref gateUsers ) != 0 )
		{
			OpenGate();
			return false;
		}

		Volatile.Write( ref moverThread, Environment.CurrentManagedThreadId );
		return true;
	}

	internal void EndMove()
	{
		Volatile.Write( ref moverThread, 0 );
		OpenGate();
	}

	void OpenGate()
	{
		lock ( gateOpened )
		{
			Volatile.Write( ref gateMoving, 0 );
			Monitor.PulseAll( gateOpened );
		}
	}

	/// <summary>
	/// Hold moves (set while a load is going on, <c>BackendDevice.Loading</c>): what loads makes and uploads all the time, and
	/// a move waits for the GPU; blocks drain once it's over.
	/// </summary>
	public bool HoldRelocation
	{
		get => Volatile.Read( ref holdRelocation );
		set => Volatile.Write( ref holdRelocation, value );
	}

	bool holdRelocation;

	/// <summary>Device buffers moved out of blocks being drained so far, and their bytes.</summary>
	public long RelocatedBuffers { get; private set; }

	/// <inheritdoc cref="RelocatedBuffers"/>
	public long RelocatedBufferBytes { get; private set; }

	/// <summary>Textures moved out of blocks being drained so far, and their bytes.</summary>
	public long RelocatedTextures { get; private set; }

	/// <inheritdoc cref="RelocatedTextures"/>
	public long RelocatedTextureBytes { get; private set; }

	/// <summary>Moves done (each waits for the GPU to finish what was sent), and moves put off because something was recording.</summary>
	public long Relocations { get; private set; }

	/// <inheritdoc cref="Relocations"/>
	public long RelocationsPutOff { get; private set; }

	/// <summary>Blocks left undrained because something in them can't move, or had no room in the others, so far.</summary>
	public long RelocationsRefused { get; private set; }

	/// <inheritdoc cref="RelocationsRefused"/>
	public long RelocationsWithoutRoom { get; private set; }

	/// <summary>
	/// Seconds from one move to the next at least: each waits for the GPU to finish everything sent, a frame's hitch, and
	/// after a load the drains of one kind after another made them every few frames. <c>BOREALIS_RELOCATION_SPACING</c>
	/// sets it (0: every frame that has one).
	/// </summary>
	public static double RelocationSpacing { get; set; } = double.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_RELOCATION_SPACING" ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var spacing ) ? spacing : 0.25;

	// When (Stopwatch ticks) the last move began, 0 before the first
	long lastRelocation;

	/// <summary>Moves put off until the block their drain makes on a worker is there (<see cref="MemoryAllocator.MakeDrainBlocksAhead"/>).</summary>
	public long RelocationsAwaitingBlock { get; private set; }

	// Set by a copy that found its drain's block still being made
	bool drainBlockComing;

	/// <summary>Frames <see cref="FrameStarts"/> remembers, a power of two.</summary>
	internal const int FrameHistory = 16384;

	/// <summary>
	/// When each of the last <see cref="FrameHistory"/> frames began (<see cref="System.Diagnostics.Stopwatch"/> ticks at
	/// <see cref="BeginFrame"/>, by frame number modulo the length), for finding long frames after the fact.
	/// </summary>
	internal readonly long[] FrameStarts = new long[FrameHistory];

	/// <summary>Moves <see cref="RelocationFrames"/> remembers, a power of two.</summary>
	internal const int RelocationHistory = 256;

	/// <summary>
	/// The last <see cref="RelocationHistory"/> moves (by <see cref="Relocations"/> modulo the length): the frame each ran
	/// in, its ticks in all (copies made, the wait, the copy, the swaps), and its ticks up to the GPU going idle.
	/// </summary>
	internal readonly ulong[] RelocationFrames = new ulong[RelocationHistory];

	/// <inheritdoc cref="RelocationFrames"/>
	internal readonly long[] RelocationTicks = new long[RelocationHistory], RelocationWaitTicks = new long[RelocationHistory];

	/// <summary>Bindings of persistent sets written again because what they name moved, for the tests.</summary>
	internal int RelocatedBindings { get; private set; }

	// The buffers bound to the bindless vertex cache and pipeline texture bindings (SetBindlessBuffer), rewritten if moved
	BufferHandle vertexCacheBuffer, pipelineTexturesBuffer;

	// Scratch, kept so a move allocates nothing once warm
	readonly List<MemoryBlock> drainingBlocks = new();
	readonly List<ulong> owners = new();
	readonly List<(BufferHandle Moving, BufferHandle Copy)> bufferMoves = new();
	readonly List<(TextureHandle Moving, TextureHandle Copy)> textureMoves = new();
	readonly HashSet<BufferHandle> movedBuffers = new();
	readonly HashSet<TextureHandle> movedTextures = new();
	readonly HashSet<TextureViewHandle> movedViews = new();
	readonly List<ulong> oldViews = new();

	[System.Runtime.CompilerServices.InlineArray( 2 )]
	struct RelocationWaitPoints
	{
		SyncPoint first;
	}

	/// <summary>
	/// In <see cref="BeginFrame"/>: while the allocator drains a block that isn't content, move what's in it. Put off to the
	/// next frame while anything records. Make the copies in room the other blocks have, then wait for the GPU to finish
	/// what was sent, copy and swap them in. A block with something that can't move, or no room for it, is left without waiting.
	/// </summary>
	void RelocateDraining()
	{
		if ( !Allocator.AnyDrainingToMove || IsLost || HoldRelocation ) return;
		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		if ( lastRelocation != 0 && System.Diagnostics.Stopwatch.GetElapsedTime( lastRelocation, started ).TotalSeconds < RelocationSpacing ) return;

		if ( !TryBeginMove() )
		{
			RelocationsPutOff++;
			return;
		}

		CommandList list = null;
		var copied = false;
		var published = false;
		try
		{
			if ( !PrepareMoves() ) return;

			// The previously recorded work is sent before the copy. A graphics barrier orders same-queue access;
			// the timeline wait brings compute writes into the copy's memory dependency without an idle CPU wait.
			Flush();
			list = BeginCommandList( QueueType.Graphics, "Relocation" );
			list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead | MemoryAccess.TransferWrite );
			foreach ( var (moving, copy) in bufferMoves ) CopyBufferFor( moving, copy, list );
			foreach ( var (moving, copy) in textureMoves ) CopyTextureFor( moving, copy, list );
			list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
			var waits = new RelocationWaitPoints();
			waits[0] = Capabilities.AsyncCompute ? LastFlushed( QueueType.Compute ) : default;
			waits[1] = RelocationWaitsForTests?.Invoke() ?? default;
			var point = Submit( list, waits );
			WaitFor( point, QueueWaitReason.Relocation );
			copied = SeenToFinish( point );
			TryRecycle( list, point );
			if ( !copied ) return;
			PublishQueueResourceWrites( point );
			var waited = System.Diagnostics.Stopwatch.GetTimestamp();

			foreach ( var (moving, copy) in textureMoves )
				if ( Textures.IsAlive( moving.Index, moving.Generation ) ) takingImageOf[moving] = copy;
			MakeViewsAhead();

			// Each handle takes its copy's memory, its bindless slots with it; a failure part way swaps back what it swapped
			Relocations++;
			Breadcrumb( "block moves swap in, buffers*65536+textures:", bufferMoves.Count * 65536L + textureMoves.Count );
			try
			{
				foreach ( var (moving, copy) in bufferMoves ) MoveBuffer( moving, copy );
				foreach ( var (moving, copy) in textureMoves ) MoveTexture( moving, copy );
			}
			catch
			{
				DestroyViewsAhead();
				UndoMoves();
				throw;
			}
			published = true;

			// The views made ahead go in, in their slots
			PutViewsIn();

			// The bindings that name what moved point at the new buffers and images. The old ones (the copies' handles hold them
			// now) go as anything destroyed does, once the frame is done: work recorded from here on can't name them, but a stale
			// bindless index (a view destroyed this frame, still in some record) reads memory that's still there
			if ( movedBuffers.Count > 0 ) RelocatedBindings += RewriteSets( new BuffersIn( movedBuffers ) );
			if ( movedTextures.Count > 0 ) RelocatedBindings += RewriteSets( new TexturesIn( movedTextures, movedViews ) );

			var slot = (int)((Relocations - 1) & (RelocationHistory - 1));
			RelocationFrames[slot] = FrameNumber;
			RelocationTicks[slot] = System.Diagnostics.Stopwatch.GetTimestamp() - started;
			RelocationWaitTicks[slot] = waited - started;
			lastRelocation = started;
		}
		finally
		{
			DestroyViewsAhead();
			try
			{
				if ( published )
				{
					foreach ( var view in oldViews ) DestroyViewLater( view );
					foreach ( var (_, copy) in bufferMoves ) Destroy( copy );
					foreach ( var (_, copy) in textureMoves ) Destroy( copy );
				}
				else if ( !copied && list?.Submitted.IsValid == true ) AbandonCopies();
				else
				{
					if ( !copied ) list?.Discard();
					ReleaseCopies( 0, 0 );
				}
			}
			finally
			{
				takingImageOf.Clear();
				bufferMoves.Clear();
				textureMoves.Clear();
				movedBuffers.Clear();
				movedTextures.Clear();
				movedViews.Clear();
				oldViews.Clear();
				EndMove();
			}
		}
	}

	/// <summary>
	/// Make a copy in another block of everything alive in the blocks being drained (<see cref="bufferMoves"/>,
	/// <see cref="textureMoves"/>), before waiting for anything. A block with something that can't move, or without room for
	/// all of it, is given up and its copies freed. Whether anything is left to move: once everything has, what's left in a
	/// block was destroyed and goes with its frame.
	/// </summary>
	bool PrepareMoves()
	{
		drainingBlocks.Clear();
		Allocator.DrainingToMove( drainingBlocks );
		foreach ( var block in drainingBlocks )
		{
			var (buffersFrom, texturesFrom) = (bufferMoves.Count, textureMoves.Count);
			owners.Clear();
			Allocator.CollectOwners( block, owners );
			foreach ( var owner in owners )
			{
				var movable = Movable( owner, block.Images );
				if ( movable is null ) continue;

				var (index, generation) = ((uint)owner, (uint)(owner >> 32));
				var made = movable.Value && (block.Images ? CopyFor( new TextureHandle( index, generation ) ) : CopyFor( new BufferHandle( index, generation ) ));
				if ( made ) continue;

				// The block this drain may make is being made on a worker: its moves wait for it, without the block being given up
				if ( drainBlockComing )
				{
					drainBlockComing = false;
					RelocationsAwaitingBlock++;
					ReleaseCopies( buffersFrom, texturesFrom );
					break;
				}

				// Something in it can never move, or has no room in the others: leave the block, without waiting for the GPU
				if ( movable.Value ) RelocationsWithoutRoom++;
				else RelocationsRefused++;
				Allocator.Abandon( block );
				ReleaseCopies( buffersFrom, texturesFrom );
				break;
			}
		}

		drainingBlocks.Clear();
		owners.Clear();
		return bufferMoves.Count + textureMoves.Count > 0;
	}

	/// <summary>
	/// Whether what an allocation holds can move: null when it was destroyed (it goes with its frame), false for a pinned
	/// resource, a swap chain image, a texture whose layout isn't known and a buffer outside device memory.
	/// </summary>
	bool? Movable( ulong owner, bool images )
	{
		var (index, generation) = ((uint)owner, (uint)(owner >> 32));
		if ( images )
		{
			if ( index == 0 || index >= Textures.Limit ) return null;
			ref var texture = ref Textures.At( index, out var current );
			if ( current != generation || texture.Image == 0 ) return null;
			return !texture.External && !texture.Pinned;
		}

		if ( index == 0 || index >= Buffers.Limit ) return null;
		ref var buffer = ref Buffers.At( index, out var now );
		if ( now != generation || buffer.Buffer == 0 ) return null;
		return buffer.Location == MemoryLocation.Device && !buffer.Pinned;
	}

	/// <summary>A copy of a buffer (its info, not its contents yet) in room other blocks have, into <see cref="bufferMoves"/>; false when there's none.</summary>
	bool CopyFor( BufferHandle buffer )
	{
		MemoryAllocator.ExistingBlocksOnly = true;
		try
		{
			var record = Get( buffer );
			bufferMoves.Add( (buffer, CreateBuffer( new BufferInfo { Size = record.Size, Usage = record.Usage, Memory = record.Location, Name = record.Name } )) );
			return true;
		}
		catch ( GpuException e ) when ( e.Result == (int)VkResult.ErrorFragmentedPool )
		{
			return false;
		}
		catch ( GpuException e ) when ( e.Result == (int)MemoryAllocator.DrainBlockComing )
		{
			drainBlockComing = true;
			return false;
		}
		catch ( ArgumentException )
		{
			return true;
		}
		finally
		{
			MemoryAllocator.ExistingBlocksOnly = false;
		}
	}

	/// <summary>A copy of a texture (its info) in room other blocks have, into <see cref="textureMoves"/>; false when there's none.</summary>
	bool CopyFor( TextureHandle texture )
	{
		MemoryAllocator.ExistingBlocksOnly = true;
		try
		{
			var info = Get( texture ).Info;
			textureMoves.Add( (texture, CreateTextureReplacement( info )) );
			return true;
		}
		catch ( GpuException e ) when ( e.Result == (int)VkResult.ErrorFragmentedPool )
		{
			return false;
		}
		catch ( GpuException e ) when ( e.Result == (int)MemoryAllocator.DrainBlockComing )
		{
			drainBlockComing = true;
			return false;
		}
		catch ( ArgumentException )
		{
			return true;
		}
		finally
		{
			MemoryAllocator.ExistingBlocksOnly = false;
		}
	}

	/// <summary>
	/// Free the copies from these indices on, and forget them: an unused copy never reached the GPU; after a move each holds
	/// the old buffer or image, which nothing pending uses.
	/// </summary>
	void ReleaseCopies( int buffersFrom, int texturesFrom )
	{
		for ( int i = buffersFrom; i < bufferMoves.Count; i++ ) FreeBufferNow( Buffers.Remove( bufferMoves[i].Copy.Index, bufferMoves[i].Copy.Generation ) );
		for ( int i = texturesFrom; i < textureMoves.Count; i++ ) FreeTexture( Textures.Remove( textureMoves[i].Copy.Index, textureMoves[i].Copy.Generation ) );
		bufferMoves.RemoveRange( buffersFrom, bufferMoves.Count - buffersFrom );
		textureMoves.RemoveRange( texturesFrom, textureMoves.Count - texturesFrom );
	}

	/// <summary>Copy a device buffer's contents into its copy (<see cref="CopyFor(BufferHandle)"/>) on <paramref name="list"/>.</summary>
	void CopyBufferFor( BufferHandle buffer, BufferHandle copy, CommandList list )
	{
		// Destroyed meanwhile: its copy goes, and it goes with its frame
		if ( !Buffers.IsAlive( buffer.Index, buffer.Generation ) ) return;
		list.CopyBuffer( buffer, 0, copy, 0, Get( buffer ).Size );
	}

	/// <summary>
	/// Move a device buffer into its copy once the copy has run (<see cref="CopyBufferFor"/>): the two swap their Vulkan
	/// buffers and memory, so the handle names the new one and the copy's handle the old, which goes with it. Its bindless
	/// slot and the bindless buffers it's bound to point at the new one.
	/// </summary>
	void MoveBuffer( BufferHandle buffer, BufferHandle copy )
	{
		if ( !Buffers.IsAlive( buffer.Index, buffer.Generation ) ) return;
		SwapBuffers( buffer, copy );
		movedBuffers.Add( buffer );
		RelocatedBuffers++;
		RelocatedBufferBytes += Get( buffer ).Size;
		MovedForTests?.Invoke();
	}

	/// <summary>Called after each buffer or texture is swapped into its copy, for the tests to make a move fail part way.</summary>
	internal Action MovedForTests { get; set; }

	/// <summary>Asked as the relocation's copy is submitted: what it waits for, for the tests to hold it back.</summary>
	internal Func<SyncPoint> RelocationWaitsForTests { get; set; }

	/// <summary>
	/// A move failed part way through swapping, after its copy ran: every buffer and texture already swapped into its copy
	/// swaps back, so its handle names its own memory, which still holds its contents, and the copies are freed.
	/// </summary>
	void UndoMoves()
	{
		foreach ( var (moving, copy) in bufferMoves )
		{
			if ( movedBuffers.Contains( moving ) ) SwapBuffers( moving, copy );
		}

		foreach ( var (moving, copy) in textureMoves )
		{
			if ( movedTextures.Contains( moving ) ) SwapTextures( moving, copy );
		}
	}

	/// <summary>Swap a buffer's Vulkan buffer and memory with its copy's, and point its bindless bindings at what it holds now.</summary>
	void SwapBuffers( BufferHandle buffer, BufferHandle copy )
	{
		ref var moved = ref Get( buffer );
		ref var stand = ref Get( copy );
		(moved.Buffer, stand.Buffer) = (stand.Buffer, moved.Buffer);
		(moved.Memory, stand.Memory) = (stand.Memory, moved.Memory);
		Allocator.SetOwner( moved.Memory, OwnerOf( buffer ) );
		Allocator.SetOwner( stand.Memory, OwnerOf( copy ) );

		if ( moved.BindlessSlot > 0 ) Bindless.SetBufferSlot( moved.BindlessSlot - 1, moved.Buffer, (ulong)moved.Size );
		if ( buffer == vertexCacheBuffer ) Bindless.SetBuffer( ShaderAbi.BindlessVertexCache, moved.Buffer, (ulong)moved.Size );
		if ( buffer == pipelineTexturesBuffer ) Bindless.SetBuffer( ShaderAbi.BindlessPipelineTextures, moved.Buffer, (ulong)moved.Size );
	}

	/// <summary>
	/// Copy a texture into its copy (<see cref="CopyFor(TextureHandle)"/>) on <paramref name="list"/>: every mip and layer
	/// copied from and back to the layout it's in (<see cref="SubresourceLayouts"/>), so both end in the same layouts.
	/// </summary>
	void CopyTextureFor( TextureHandle texture, TextureHandle copy, CommandList list )
	{
		if ( !Textures.IsAlive( texture.Index, texture.Generation ) ) return;
		CopyTextureInPlace( list, texture, copy );
	}

	/// <summary>
	/// Move a texture into its copy once the copy has run (<see cref="CopyTextureFor"/>), as <see cref="MoveBuffer"/>: the
	/// two swap their images, memory and views. Its bindless slots point at the new image; views made of it are made again
	/// after (<see cref="PutViewsIn"/>).
	/// </summary>
	void MoveTexture( TextureHandle texture, TextureHandle copy )
	{
		if ( !Textures.IsAlive( texture.Index, texture.Generation ) ) return;
		SwapTextures( texture, copy );
		movedTextures.Add( texture );
		RelocatedTextures++;
		RelocatedTextureBytes += (long)Get( texture ).Memory.Size;
		MovedForTests?.Invoke();
	}

	/// <summary>Swap a texture's image, memory and views with its copy's, and point its bindless slots at what it holds now.</summary>
	void SwapTextures( TextureHandle texture, TextureHandle copy )
	{
		ref var moved = ref Get( texture );
		ref var stand = ref Get( copy );
		(moved.Image, stand.Image) = (stand.Image, moved.Image);
		(moved.Memory, stand.Memory) = (stand.Memory, moved.Memory);
		(moved.View, stand.View) = (stand.View, moved.View);
		(moved.SrgbView, stand.SrgbView) = (stand.SrgbView, moved.SrgbView);
		(moved.StorageView, stand.StorageView) = (stand.StorageView, moved.StorageView);
		(moved.Attachments, stand.Attachments) = (stand.Attachments, moved.Attachments);
		Allocator.SetOwner( moved.Memory, OwnerOf( texture ) );
		Allocator.SetOwner( stand.Memory, OwnerOf( copy ) );

		if ( moved.BindlessIndex >= 0 ) Bindless.SetTexture( moved.BindlessIndex, moved.View, moved.SrgbView );
		if ( moved.StorageIndex >= 0 ) Bindless.SetStorage( moved.StorageIndex, moved.StorageView );
	}

	/// <summary>
	/// Copy every mip and layer of <paramref name="from"/> into <paramref name="to"/> (new, undefined, the same info) and
	/// leave both in the layouts <paramref name="from"/> was in; subresources in no layout (undefined) aren't copied.
	/// </summary>
	void CopyTextureInPlace( CommandList list, TextureHandle from, TextureHandle to )
	{
		ref var source = ref Get( from );
		var info = source.Info;
		var layers = source.ArrayLayers;
		var layouts = source.Layouts;
		for ( int mip = 0; mip < info.Mips; mip++ )
		{
			for ( int layer = 0; layer < layers; layer++ )
			{
				// One copy of the whole image when its layout is one
				var whole = !layouts.Mixed;
				var layout = layouts.Of( mip, layer, layers );
				var mipCount = whole ? 0 : 1;
				var layerCount = whole ? 0 : 1;
				if ( layout != ImageLayout.Undefined )
				{
					list.Barrier( new TextureBarrier { Texture = from, OldLayout = layout, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, BaseMip = mip, MipCount = mipCount, BaseLayer = layer, LayerCount = layerCount } );
					list.Barrier( new TextureBarrier { Texture = to, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, BaseMip = mip, MipCount = mipCount, BaseLayer = layer, LayerCount = layerCount } );
					if ( whole )
					{
						for ( int m = 0; m < info.Mips; m++ ) list.CopyImage( from, to, m, 0, layers );
					}
					else list.CopyImage( from, to, mip, layer, 1 );

					list.Barrier( new TextureBarrier { Texture = from, OldLayout = ImageLayout.CopySource, NewLayout = layout, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite, BaseMip = mip, MipCount = mipCount, BaseLayer = layer, LayerCount = layerCount } );
					list.Barrier( new TextureBarrier { Texture = to, OldLayout = ImageLayout.CopyDestination, NewLayout = layout, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite, BaseMip = mip, MipCount = mipCount, BaseLayer = layer, LayerCount = layerCount } );
				}

				if ( whole ) return;
			}
		}
	}

	// Textures about to take another handle's image (a relocation's copy, a replacement's new image), and the views of them
	// made over that image before anything is swapped
	readonly Dictionary<TextureHandle, TextureHandle> takingImageOf = new();
	readonly List<(uint Index, uint Generation, ulong View)> viewsAhead = new();

	/// <summary>Called before each view is made ahead (<see cref="MakeViewsAhead"/>) with how many are made so far, for the tests to make one fail.</summary>
	internal Action<int> MakingViewForTests { get; set; }

	/// <summary>
	/// Make every view of a texture in <see cref="takingImageOf"/> over the image it's taking, before anything is swapped:
	/// one that can't be made destroys those made and throws, with nothing changed.
	/// </summary>
	void MakeViewsAhead()
	{
		if ( takingImageOf.Count == 0 ) return;
		try
		{
			lock ( textureViews )
			{
				foreach ( var (texture, source) in takingImageOf )
				{
					if ( !textureViews.TryGetValue( texture, out var children ) ) continue;
					foreach ( var handle in children )
					{
						ref var view = ref Get( handle );
						MakingViewForTests?.Invoke( viewsAhead.Count );
						viewsAhead.Add( (handle.Index, handle.Generation, MakeViewOf( Get( source ), view.Info, out _ )) );
					}
				}
			}
		}
		catch
		{
			DestroyViewsAhead();
			throw;
		}
	}

	/// <summary>Destroy the views made ahead that didn't go in: nothing ever named them.</summary>
	void DestroyViewsAhead()
	{
		foreach ( var (_, _, made) in viewsAhead ) Vk.vkDestroyImageView( Vk.Device, made, null );
		viewsAhead.Clear();
	}

	/// <summary>
	/// Once the textures have swapped: each view made ahead takes its view's place, keeping its handle and bindless slots;
	/// the view it replaces goes once the frame is done.
	/// </summary>
	void PutViewsIn()
	{
		foreach ( var (index, generation, made) in viewsAhead )
		{
			ref var view = ref Views.At( index, out var now );
			if ( now != generation || view.View == 0 || !movedTextures.Contains( view.Texture ) )
			{
				// Its texture didn't swap (destroyed meanwhile): nothing names the view made for it
				Vk.vkDestroyImageView( Vk.Device, made, null );
				continue;
			}

			oldViews.Add( view.View );
			view.View = made;
			if ( view.BindlessIndex >= 0 ) Bindless.SetTexture( view.BindlessIndex, view.View, view.View );
			if ( view.StorageIndex >= 0 ) Bindless.SetStorage( view.StorageIndex, view.View );
			movedViews.Add( new TextureViewHandle( index, generation ) );
		}

		viewsAhead.Clear();
	}

	/// <summary>
	/// The copies of a move that won't happen, after they were sent to the GPU: destroyed as anything is, so they go once the
	/// GPU is seen past the frame that wrote them (on a device lost to a host timeout too), not before and not never.
	/// </summary>
	void AbandonCopies()
	{
		foreach ( var (_, copy) in bufferMoves )
		{
			if ( Buffers.IsAlive( copy.Index, copy.Generation ) ) Destroy( copy );
		}

		foreach ( var (_, copy) in textureMoves )
		{
			if ( Textures.IsAlive( copy.Index, copy.Generation ) ) Destroy( copy );
		}

		CopiesAbandoned += bufferMoves.Count + textureMoves.Count;
	}

	/// <summary>Copies of moves that didn't happen once sent to the GPU, destroyed after it (<see cref="AbandonCopies"/>), for the tests.</summary>
	internal int CopiesAbandoned { get; private set; }

	readonly struct BuffersIn( HashSet<BufferHandle> buffers ) : IBindingFilter
	{
		public void Collect( Device device )
		{
			foreach ( var handle in buffers ) device.AddSetUsers( BoundResource.Of( handle ) );
		}

		public bool Names( in Binding binding ) => (binding.Type is BindingType.UniformBuffer or BindingType.UniformBufferDynamic or BindingType.StorageBuffer) && buffers.Contains( binding.Buffer );
	}

	readonly struct TexturesIn( HashSet<TextureHandle> textures, HashSet<TextureViewHandle> views ) : IBindingFilter
	{
		public void Collect( Device device )
		{
			foreach ( var handle in textures ) device.AddSetUsers( BoundResource.Of( handle ) );
			foreach ( var handle in views ) device.AddSetUsers( BoundResource.Of( handle ) );
		}

		public bool Names( in Binding binding ) => (binding.Type is BindingType.SampledTexture or BindingType.StorageTexture) && (binding.View.IsValid ? views.Contains( binding.View ) : textures.Contains( binding.Texture ));
	}

	/// <summary>
	/// A submitted list's texture barriers, in the order recorded: the layouts its textures are left in once it has run.
	/// Under its queue's submit lock, so a queue's lists apply in the order they run.
	/// </summary>
	DeviceMessage? ApplySubmittedLayouts( CommandList list )
	{
		var changes = list.LayoutChanges;
		if ( changes.IsEmpty ) return null;
		DeviceMessage? diagnostic = null;
		lock ( layoutLock )
		{
			foreach ( ref readonly var change in changes )
			{
				if ( !Textures.IsAlive( change.Texture.Index, change.Texture.Generation ) ) continue;
				ref var record = ref Get( change.Texture );
				if ( checkBarrierLayouts ) diagnostic ??= CheckOldLayout( list, change, record );
				record.Layouts.Apply( change.BaseMip, change.MipCount, change.BaseLayer, change.LayerCount, change.NewLayout, record.Info.Mips, record.ArrayLayers );
			}
		}
		return diagnostic;
	}

	readonly object layoutLock = new();

	// DeviceOptions.Validation, with or without the validation layer: CheckOldLayout is the device's own
	readonly bool checkBarrierLayouts;

	/// <summary>
	/// With validation: a submitted barrier moves its subresources from where the lists submitted before left them. Its old
	/// layout was taken when it was recorded; a list recorded beside another that moved the texture, and submitted after it,
	/// would move it from the wrong one.
	/// </summary>
	DeviceMessage? CheckOldLayout( CommandList list, in TextureBarrier change, in TextureRecord record )
	{
		if ( change.OldLayout == ImageLayout.Undefined ) return null;
		var mips = Math.Max( record.Info.Mips, 1 );
		var layers = Math.Max( record.ArrayLayers, 1 );
		var mipEnd = change.MipCount > 0 ? Math.Min( change.BaseMip + change.MipCount, mips ) : mips;
		var layerEnd = change.LayerCount > 0 ? Math.Min( change.BaseLayer + change.LayerCount, layers ) : layers;
		for ( int mip = change.BaseMip; mip < mipEnd; mip++ )
		{
			for ( int layer = change.BaseLayer; layer < layerEnd; layer++ )
			{
				var tracked = record.Layouts.Of( mip, layer, layers );
				if ( tracked == change.OldLayout ) continue;
				return new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.BarrierOldLayout", $"'{list.Name}' moves '{record.Info.Name}' mip {mip} layer {layer} from {change.OldLayout}, but the lists submitted before left it in {tracked}" );
			}
		}
		return null;
	}

	/// <summary>The layout the device last saw a texture's mip and layer left in by submitted work, for the tests.</summary>
	internal ImageLayout LayoutOf( TextureHandle texture, int mip = 0, int layer = 0 )
	{
		lock ( layoutLock )
		{
			ref var record = ref Get( texture );
			return record.Layouts.Of( mip, layer, record.ArrayLayers );
		}
	}

	/// <summary>What an allocation holds, for <see cref="MemoryAllocator.SetOwner"/>: a handle's index and generation.</summary>
	static ulong OwnerOf( BufferHandle buffer ) => buffer.Index | ((ulong)buffer.Generation << 32);

	/// <inheritdoc cref="OwnerOf(BufferHandle)"/>
	static ulong OwnerOf( TextureHandle texture ) => texture.Index | ((ulong)texture.Generation << 32);

	void DestroyViewLater( ulong view ) => Defer( new Garbage( GarbageKind.ImageView, Native: view ) );

	/// <summary>Free a buffer at once: only when no pending work can use it.</summary>
	void FreeBufferNow( in BufferRecord record ) => FreeBufferNow( record.Buffer, record.Memory, record.BindlessSlot );

	void FreeBufferNow( ulong buffer, in Allocation memory, int bindlessSlot )
	{
		if ( bindlessSlot > 0 ) Bindless.RemoveBuffer( bindlessSlot - 1 );
		Vk.vkDestroyBuffer( Vk.Device, buffer, null );
		FreeMemory( memory );
	}
}
