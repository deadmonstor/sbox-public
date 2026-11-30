using Borealis.Gpu.Vulkan;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// A Vulkan queue and the timeline semaphore its submissions signal, one value each.
/// </summary>
internal sealed unsafe class DeviceQueue : IDisposable
{
	readonly VkDeviceApi vk;
	readonly Device device;
	public readonly nint Handle;
	public readonly uint Family;
	public readonly QueueType Type;
	public readonly ulong Timeline;
	public readonly object SubmitLock = new();

	/// <summary>
	/// Held around each Vulkan call on the queue itself (<c>vkQueueSubmit2</c>, <c>vkQueuePresentKHR</c>), which Vulkan wants
	/// externally synchronised. Taken inside <see cref="SubmitLock"/> by submissions; a present takes this alone, so what only
	/// keeps the queue's books (the frame switch with nothing held) doesn't wait for a present on another thread.
	/// </summary>
	public readonly object HandleLock = new();

	ulong reserved, submitted;
	ulong completed;

	/// <summary>Lists submitted to go with the next submission (<see cref="Device.SubmitLater"/>). Use with <see cref="SubmitLock"/> held.</summary>
	public readonly List<nint> Pending = new();
	public readonly List<int> PendingMarkers = new();

	/// <summary>The last value a submission made to the GPU signals; <see cref="Submitted"/> is past it while lists are pending.</summary>
	public ulong Flushed;

	/// <summary>The last pending list, when it ended with its rendering scope suspended (<see cref="CommandList.EndsSuspended"/>).</summary>
	public CommandList Suspended;

	/// <summary>The value the last submission signals.</summary>
	public ulong Submitted => Math.Max( Volatile.Read( ref submitted ), Volatile.Read( ref Flushed ) );

	public DeviceQueue( Device device, VkDeviceApi vk, uint family, QueueType type )
	{
		this.vk = vk;
		this.device = device;
		Family = family;
		Type = type;

		nint queue;
		vk.vkGetDeviceQueue( vk.Device, family, 0, &queue );
		Handle = queue;

		var timelineInfo = new VkSemaphoreTypeCreateInfo { sType = VkStructureType.SemaphoreTypeCreateInfo, semaphoreType = Vulkan.Vk.SemaphoreTimeline };
		var info = new VkSemaphoreCreateInfo { sType = VkStructureType.SemaphoreCreateInfo, pNext = &timelineInfo };
		ulong semaphore;
		vk.vkCreateSemaphore( vk.Device, &info, null, &semaphore ).Check( "vkCreateSemaphore (timeline)" );
		Timeline = semaphore;
		device.SetName( VkObjectType.Semaphore, semaphore, $"{type} timeline" );
	}

	/// <summary>
	/// The value the GPU has reached; everything submitted once the driver says the device is lost. A device taken as lost on
	/// a host timeout alone (<see cref="Device.IsHung"/>) still reads the timeline: its GPU may yet be running what was submitted.
	/// </summary>
	public ulong Completed
	{
		get
		{
			var seen = Volatile.Read( ref completed );
			if ( seen >= Submitted ) return seen;

			// Nothing more will finish on a lost device: what was submitted counts as done, so its resources can be freed
			if ( device.IsLost && !device.IsHung ) return Submitted;

			ulong value;
			var result = vk.vkGetSemaphoreCounterValue( vk.Device, Timeline, &value );
			if ( result != VkResult.Success && device.IsHung )
			{
				if ( device.DriverSaysLost( result, "vkGetSemaphoreCounterValue", Type ) ) return Submitted;
				return Volatile.Read( ref completed );
			}

			device.Check( result, "vkGetSemaphoreCounterValue", Type );

			// Past anything submitted: the driver signalled everything pending because the device is lost, before any call
			// returned VK_ERROR_DEVICE_LOST. Nothing may be submitted after it (a signal below the timeline's value is invalid)
			var lastReserved = Volatile.Read( ref reserved );
			if ( value > lastReserved )
			{
				device.MarkLost( $"The {Type} timeline jumped to {value} past the {lastReserved} reserved", byDriver: true, call: "vkGetSemaphoreCounterValue", result: "the timeline signalled past what was submitted", queue: Type );
				return Submitted;
			}

			while ( value > seen )
			{
				var previous = Interlocked.CompareExchange( ref completed, value, seen );
				if ( previous == seen ) return value;
				seen = previous;
			}
			return seen;
		}
	}

	/// <summary>The value the GPU had reached when last asked, without asking it.</summary>
	public ulong CompletedSeen => Volatile.Read( ref completed );

	/// <summary>Reuse the last known progress before asking Vulkan for the current counter.</summary>
	public bool HasReached( ulong value ) => CompletedSeen >= value || Completed >= value;

	/// <summary>Take the next value for a submission. Call with <see cref="SubmitLock"/> held.</summary>
	public ulong Next() => ++reserved;

	/// <summary>Publish a value once its submission owns the recorded lists.</summary>
	public void Commit( ulong value ) => Volatile.Write( ref submitted, value );

	/// <summary>Give back the value <see cref="Next"/> took for a submission Vulkan didn't take. Call with <see cref="SubmitLock"/> held.</summary>
	public void GiveBack( ulong value )
	{
		if ( Volatile.Read( ref reserved ) == value ) Volatile.Write( ref reserved, value - 1 );
	}

	/// <summary>
	/// Wait on the CPU until the GPU reaches <paramref name="value"/>, which must have been submitted. Returns at once when the
	/// device is lost, and takes it as lost if the GPU stops getting anywhere (<see cref="Device.HangSeconds"/>). The
	/// <see cref="Stopwatch"/> ticks it waited: 0 when the GPU was there already.
	/// </summary>
	public long Wait( ulong value )
	{
		if ( device.IsLost || HasReached( value ) ) return 0;

		// A value nothing will signal would be waited for forever
		if ( value > Volatile.Read( ref Flushed ) ) throw new InvalidOperationException( $"{Type} {value} hasn't been submitted to the GPU (flushed {Volatile.Read( ref Flushed )}, submitted {Submitted})" );

		var start = Stopwatch.GetTimestamp();
		device.WaitForTimeline( this, value );
		return Stopwatch.GetTimestamp() - start;
	}

	public void Dispose() => vk.vkDestroySemaphore( vk.Device, Timeline, null );
}

public sealed unsafe partial class Device
{
	DeviceQueue graphicsQueue;
	DeviceQueue computeQueue;

	internal DeviceQueue QueueFor( QueueType type ) => type == QueueType.Compute ? computeQueue : graphicsQueue;

	/// <summary>
	/// What one frame in flight used: the command lists recorded in it and how far each queue had got when it closed.
	/// </summary>
	sealed class Frame
	{
		public ulong Graphics, Compute;
		public readonly List<CommandList> Lists = new();
	}

	Frame[] frames;
	Frame frame;
	readonly ConcurrentBag<CommandList>[] freeLists = [new(), new()];
	/// <summary>Free upload pages of each size (<see cref="CommandList.PageSizes"/>).</summary>
	internal readonly UploadPagePool[] FreePages = [new(), new(), new()];

	/// <summary>Bytes of upload pages there are, free or in lists.</summary>
	internal long UploadPageBytes;

	/// <summary>Upload pages lists have taken so far (made or recycled), for measuring.</summary>
	internal long UploadPagesTaken;

	/// <summary>Pages of the biggest size lists had to make since the last frame began, none being free.</summary>
	internal long UploadPageMisses;

	/// <summary>Pages of the biggest size made ahead on a worker so far (<see cref="MakeUploadPagesAhead"/>), for tests.</summary>
	internal long UploadPagesAhead;

	/// <summary>The most pages of the biggest size made ahead at a frame's start.</summary>
	internal const int MaxUploadPagesAhead = 16;

	int makingUploadPages;

	/// <summary>Whether pages are being made ahead on a worker now (<see cref="MakeUploadPagesAhead"/>), for tests.</summary>
	internal bool MakingUploadPagesAhead => Volatile.Read( ref makingUploadPages ) != 0;

	/// <summary>
	/// At a frame's start: when lists had to make pages of the biggest size last frame (none were free), make twice as many on
	/// a worker, up to <see cref="MaxUploadPagesAhead"/>, so the frames of a burst (a map's first frames, a new view) find
	/// them free rather than each making its own on the recording thread (the driver's allocation, about a millisecond
	/// each). Unused ones are trimmed with the other free pages (<see cref="TrimSpares"/>).
	/// </summary>
	void MakeUploadPagesAhead()
	{
		var misses = Interlocked.Exchange( ref UploadPageMisses, 0 );
		if ( misses == 0 || IsLost || Volatile.Read( ref makingUploadPages ) != 0 ) return;
		var count = (int)Math.Min( misses * 2, MaxUploadPagesAhead );
		Interlocked.Exchange( ref makingUploadPages, 1 );
		ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (device, count) = state;
			try
			{
				var largest = CommandList.PageSizes.Length - 1;
				for ( int i = 0; i < count && !device.disposed && !device.IsLost; i++ )
				{
					device.FreePages[largest].Add( CommandList.CreatePage( device, CommandList.PageSizes[largest], largest ) );
					Interlocked.Increment( ref device.UploadPagesAhead );
				}
			}
			catch ( GpuException )
			{
				// Out of memory ahead: the list that needs a page reports it
			}
			finally
			{
				Volatile.Write( ref device.makingUploadPages, 0 );
			}
		}, (this, count), preferLocal: false );
	}

	/// <summary>Destroy an upload page once the GPU is done with it.</summary>
	// Pages made for one big request (CommandList.BigPageSize), kept for the next ones: a streamed texture's large mips came each
	// with an allocation from the driver on the thread writing it, a few milliseconds, and its free later
	readonly List<UploadPage> freeBigPages = new();
	long freeBigPageBytes;

	/// <summary>Bytes of big upload pages kept free at most (<see cref="ReturnBigPage"/>); the oldest go past it.</summary>
	internal const long MaxFreeBigPageBytes = 64L << 20;

	/// <summary>Big upload pages made so far, and those taken again from the free ones, for tests.</summary>
	internal long BigPagesMade, BigPagesReused;

	/// <summary>A kept big page holding at least <paramref name="size"/> bytes, the smallest; null when none does. Any thread.</summary>
	internal UploadPage TakeBigPage( long size )
	{
		lock ( freeBigPages )
		{
			var best = -1;
			for ( int i = 0; i < freeBigPages.Count; i++ )
			{
				if ( freeBigPages[i].Size >= size && (best < 0 || freeBigPages[i].Size < freeBigPages[best].Size) ) best = i;
			}

			if ( best < 0 )
			{
				BigPagesMade++;
				return null;
			}

			var page = freeBigPages[best];
			freeBigPages.RemoveAt( best );
			freeBigPageBytes -= page.Size;
			BigPagesReused++;
			return page;
		}
	}

	/// <summary>A big page its list is done with: kept for the next big request, unless that keeps more than <see cref="MaxFreeBigPageBytes"/>.</summary>
	internal void ReturnBigPage( UploadPage page )
	{
		page.Used = 0;
		page.FreeFrame = FrameNumber;
		lock ( freeBigPages )
		{
			freeBigPages.Add( page );
			freeBigPageBytes += page.Size;
			while ( freeBigPageBytes > MaxFreeBigPageBytes )
			{
				var oldest = freeBigPages[0];
				freeBigPages.RemoveAt( 0 );
				freeBigPageBytes -= oldest.Size;
				DestroyPage( oldest );
			}
		}
	}

	/// <summary>Free the big pages unused for <see cref="UploadPageIdleFrames"/> (<see cref="TrimSpares"/>), the oldest first.</summary>
	void TrimBigPages()
	{
		UploadPage idle = null;
		lock ( freeBigPages )
		{
			if ( freeBigPages.Count > 0 && FrameNumber - freeBigPages[0].FreeFrame >= UploadPageIdleFrames )
			{
				idle = freeBigPages[0];
				freeBigPages.RemoveAt( 0 );
				freeBigPageBytes -= idle.Size;
			}
		}

		// One a frame: each is a free in the driver
		if ( idle is not null ) DestroyPage( idle );
	}

	/// <summary>Big upload pages kept free, for tests.</summary>
	internal int FreeBigPageCount
	{
		get
		{
			lock ( freeBigPages ) return freeBigPages.Count;
		}
	}

	internal void DestroyPage( UploadPage page )
	{
		Interlocked.Add( ref UploadPageBytes, -page.Size );
		CountPage( Get( page.Buffer ).Memory.Block, -page.Size );
		Destroy( page.Buffer );
	}

	// Descriptor pools for command lists' transient sets, shared by every list: a list keeps one when its frame retires and
	// gives the rest back reset, and a recording thread takes one rather than making one (making them cost ~70 ms of
	// recording in a map's first seconds). When few are left, more are made ahead on a worker
	readonly ConcurrentBag<ulong> freeDescriptorPools = new();
	int freeDescriptorPoolCount;
	int makingDescriptorPools;
	const int DescriptorPoolsLow = 8;

	/// <summary>Descriptor pools made for command lists so far, for tests and reports.</summary>
	public int DescriptorPoolsMade => descriptorPoolsMade;

	int descriptorPoolsMade;

	/// <summary>Descriptor pools made where a recording thread asked, for want of a spare, for tests.</summary>
	internal int DescriptorPoolsMadeTaking => descriptorPoolsMadeTaking;

	int descriptorPoolsMadeTaking;

	/// <summary>A reset descriptor pool for a command list's transient sets: a spare, else a new one.</summary>
	internal ulong TakeDescriptorPool()
	{
		if ( !TryTakeDescriptorPool( out var pool ) )
		{
			pool = CreateDescriptorPool();
			Interlocked.Increment( ref descriptorPoolsMadeTaking );
		}

		if ( Volatile.Read( ref freeDescriptorPoolCount ) < DescriptorPoolsLow && Interlocked.CompareExchange( ref makingDescriptorPools, 1, 0 ) == 0 )
		{
			ThreadPool.UnsafeQueueUserWorkItem( static device =>
			{
				try
				{
					for ( int i = 0; i < DescriptorPoolsLow; i++ ) device.ReturnDescriptorPool( device.CreateDescriptorPool() );
				}
				catch ( GpuException )
				{
					// Out of memory ahead: the list that needs a pool reports it
				}
				finally
				{
					Volatile.Write( ref device.makingDescriptorPools, 0 );
				}
			}, this, preferLocal: false );
		}

		return pool;
	}

	/// <summary>A command list's descriptor pool, reset, back for any list.</summary>
	internal void ReturnDescriptorPool( ulong pool )
	{
		Interlocked.Increment( ref freeDescriptorPoolCount );
		freeDescriptorPools.Add( pool );
	}

	bool TryTakeDescriptorPool( out ulong pool )
	{
		if ( !freeDescriptorPools.TryTake( out pool ) ) return false;
		Interlocked.Decrement( ref freeDescriptorPoolCount );
		return true;
	}

	ulong CreateDescriptorPool()
	{
		var sizes = stackalloc VkDescriptorPoolSize[5];
		sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBuffer, descriptorCount = 1024 };
		sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 1024 };
		sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = 1024 };
		sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 256 };
		sizes[4] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = 256 };

		var info = new VkDescriptorPoolCreateInfo { sType = VkStructureType.DescriptorPoolCreateInfo, maxSets = 512, poolSizeCount = 5, pPoolSizes = sizes };
		ulong descriptorPool;
		Vk.vkCreateDescriptorPool( Vk.Device, &info, null, &descriptorPool ).Check( "vkCreateDescriptorPool" );
		Interlocked.Increment( ref descriptorPoolsMade );
		return descriptorPool;
	}
	readonly List<SwapChain> swapChains = new();

	/// <summary>Frames begun so far; the first is 0. Read on any thread: frames may begin on a thread of their own.</summary>
	public ulong FrameNumber
	{
		get => Volatile.Read( ref frameNumber );
		private set => Volatile.Write( ref frameNumber, value );
	}

	ulong frameNumber;

	/// <summary>Which of the <see cref="FramesInFlight"/> slots the current frame uses.</summary>
	public int FrameSlot => (int)(FrameNumber % (ulong)FramesInFlight);

	/// <summary>
	/// Wait until the GPU has finished every frame before the current one, without sending anything of this one: what they
	/// used (their slots' per-frame memory) is free for this frame then.
	/// </summary>
	public void WaitForEarlierFrames()
	{
		for ( int i = 0; i < frames.Length; i++ )
		{
			if ( i == FrameSlot ) continue;
			Waited( QueueWaitReason.Drain, graphicsQueue.Wait( frames[i].Graphics ) );
			Waited( QueueWaitReason.Drain, computeQueue.Wait( frames[i].Compute ) );
		}
	}

	void CreateFrames()
	{
		frames = new Frame[FramesInFlight];
		for ( int i = 0; i < frames.Length; i++ ) frames[i] = new Frame();
		frame = frames[0];
	}

	/// <summary>
	/// Close the current frame and start the next: wait until the GPU has finished the frame that last used this slot,
	/// then recycle its command lists, upload space and descriptor sets, and free what's been destroyed since. Lists still
	/// recording are carried forward until submitted or discarded (see <see cref="CarryRecording"/>).
	/// </summary>
	public void BeginFrame()
	{
		FrameStarts[(int)((FrameNumber + 1) & (FrameHistory - 1))] = System.Diagnostics.Stopwatch.GetTimestamp();
		WatchFrame();

		SwitchFrame();
		var doing = Enter( "BeginFrame: collect garbage" );
		CollectGarbage();
		doing.Dispose();
		doing = Enter( "BeginFrame: trim spares" );
		TrimSpares();
		doing.Dispose();
		doing = Enter( "BeginFrame: upload pages ahead" );
		MakeUploadPagesAhead();
		doing.Dispose();
		doing = Enter( "BeginFrame: trim the allocator" );
		Allocator.Trim( FrameNumber );
		doing.Dispose();
		ApplySamplerSettings();
		doing = Enter( "BeginFrame: replace textures" );
		ApplyReplacements();
		doing.Dispose();
		doing = Enter( "BeginFrame: relocate" );
		RelocateDraining();
		doing.Dispose();
		doing = Enter( "BeginFrame: memory budget" );
		if ( FrameNumber % MemoryBudgetFrames == 0 ) RefreshMemoryBudget();
		doing.Dispose();
	}

	/// <summary>
	/// Held while the frame switches (the carry, the flush, the new frame number), and by <see cref="BeginList"/> while it
	/// adds a list to the frame: frames may begin on a thread of their own while others record (the game's frame thread).
	/// Taken inside the queues' submit locks, as a list made under one (scope pairing) takes it.
	/// </summary>
	readonly object frameSwitch = new();

	/// <summary>Called by <see cref="BeginFrame"/> once the frame switched, before it waits for the slot: for the tests.</summary>
	internal Action FrameSwitchedForTests { get; set; }

	void SwitchFrame()
	{
		var doing = Enter( "BeginFrame: flush" );
		var compute = computeQueue != graphicsQueue ? computeQueue : null;
		Monitor.Enter( graphicsQueue.SubmitLock );
		if ( compute is not null ) Monitor.Enter( compute.SubmitLock );
		Monitor.Enter( frameSwitch );
		try
		{
			CarryRecording();
			RememberEvent( "frame starts:", (long)FrameNumber + 1 );

			FlushLocked( graphicsQueue );
			if ( compute is not null ) FlushLocked( compute );
			frame.Graphics = graphicsQueue.Flushed;
			frame.Compute = computeQueue.Flushed;

			TagDestroyed();

			FrameNumber++;
			frame = frames[FrameSlot];
		}
		finally
		{
			Monitor.Exit( frameSwitch );
			if ( compute is not null ) Monitor.Exit( compute.SubmitLock );
			Monitor.Exit( graphicsQueue.SubmitLock );
		}

		doing.Dispose();
		FrameSwitchedForTests?.Invoke();
		doing = Enter( "BeginFrame: wait for the frame slot" );
		var waitStart = Stopwatch.GetTimestamp();
		graphicsQueue.Wait( frame.Graphics );
		computeQueue.Wait( frame.Compute );
		Interlocked.Add( ref frameSlotWaitTicks, Stopwatch.GetTimestamp() - waitStart );
		doing.Dispose();
		doing = Enter( "BeginFrame: recycle" );

		// Lists another thread began in this frame since it switched stay; those of the frame that last used the slot go. On a
		// device taken as lost on a host timeout the waits above returned without the GPU getting there: its lists stay until
		// it's seen to (or the device is disposed), as the GPU may still be running them
		var slotDone = !IsHung || (graphicsQueue.HasReached( frame.Graphics ) && computeQueue.HasReached( frame.Compute ));
		var recycle = recycling;
		lock ( frame.Lists )
		{
			var lists = frame.Lists;
			var kept = 0;
			for ( int i = 0; i < lists.Count; i++ )
			{
				var list = lists[i];
				if ( list.Frame == FrameNumber || !slotDone )
				{
					lists[kept++] = list;
					continue;
				}

				// A list submitted after its frame closed can still be running beyond that frame's wait.
				var point = list.Submitted;
				if ( point.IsValid && (!IsLost || point.Value <= Volatile.Read( ref QueueFor( point.Queue ).Flushed )) && !IsComplete( point ) )
				{
					list.Frame = FrameNumber;
					lists[kept++] = list;
					continue;
				}

				recycle.Add( list );
			}
			lists.RemoveRange( kept, lists.Count - kept );

			frame.Lists.AddRange( carried );
		}
		carried.Clear();

		// Spares before the frame's resources come back: those every frame in flight left unused (TrimSpares)
		for ( int q = 0; q < freeLists.Length; q++ ) freeListsLow[q] = Math.Min( freeListsLow[q], freeLists[q].Count );
		freeDescriptorPoolsLow = Math.Min( freeDescriptorPoolsLow, Volatile.Read( ref freeDescriptorPoolCount ) );

		foreach ( var list in recycle )
		{
			list.Recycle( resetOnBegin: true );
			freeLists[(int)list.Queue].Add( list );
			resetting.Enqueue( list );
		}

		if ( recycle.Count > 0 && Interlocked.Exchange( ref resetterQueued, 1 ) == 0 ) ThreadPool.UnsafeQueueUserWorkItem( resetter ??= new Resetter( this ), preferLocal: false );
		recycle.Clear();
		doing.Dispose();
	}

	// Lists the frame switch recycled, for a worker to reset before recorders take them (CommandList.ResetAhead); whether the
	// worker is queued, and how many run
	readonly ConcurrentQueue<CommandList> resetting = new();
	int resetterQueued, resettersRunning;
	Resetter resetter;

	sealed class Resetter( Device device ) : IThreadPoolWorkItem
	{
		public void Execute() => device.ResetQueued();
	}

	void ResetQueued()
	{
		Interlocked.Increment( ref resettersRunning );
		try
		{
			while ( true )
			{
				try
				{
					while ( resetting.TryDequeue( out var list ) )
					{
						if ( IsLost ) continue;
						try { list.ResetAhead(); }
						catch ( GpuException e ) when ( e.IsDeviceLost )
						{
							DriverSaysLost( VkResult.ErrorDeviceLost, "resetting a command list", list.Queue );
						}
						catch ( Exception )
						{
							// The next Begin retries the failed operation on the recording thread.
						}
					}
				}
				finally
				{
					Volatile.Write( ref resetterQueued, 0 );
				}

				// One queued after the last dequeue and before the flag cleared found it set: take it here
				if ( resetting.IsEmpty || Interlocked.Exchange( ref resetterQueued, 1 ) != 0 ) return;
			}
		}
		finally
		{
			Interlocked.Decrement( ref resettersRunning );
		}
	}

	/// <summary>Whether lists recycled are still waiting for their reset ahead or being reset, for the tests.</summary>
	internal bool ResettingLists => !resetting.IsEmpty || Volatile.Read( ref resettersRunning ) > 0;

	/// <summary>Let the worker resetting recycled lists finish (the lists themselves wait for it too). For disposing and the tests.</summary>
	internal void FinishResets()
	{
		resetting.Clear();
		var spin = new SpinWait();
		while ( Volatile.Read( ref resettersRunning ) > 0 ) spin.SpinOnce();
	}

	long frameSlotWaitTicks;

	/// <summary>
	/// <see cref="Stopwatch"/> ticks <see cref="BeginFrame"/> has spent waiting for the GPU to finish the frame whose slot it
	/// takes, added up: where the threads driving frames wait when the GPU is what limits the frame rate. Take the difference
	/// over a run of frames.
	/// </summary>
	public long FrameSlotWaitTicks => Interlocked.Read( ref frameSlotWaitTicks );

	// The frame's lists as BeginFrame recycles them, kept
	readonly List<CommandList> recycling = new();
	readonly List<CommandList> carried = new();

	/// <summary>Lists carried into the frame after the one they began in, for the tests.</summary>
	internal int ListsCarried { get; private set; }

	bool warnedCarried;

	/// <summary>
	/// Move unsubmitted lists to the next frame so their command buffers and upload pages aren't recycled before the
	/// GPU has finished the frame in which they are eventually submitted, including lists already closed for recording.
	/// </summary>
	void CarryRecording()
	{
		lock ( frame.Lists )
		{
			var lists = frame.Lists;
			var kept = 0;
			for ( int i = 0; i < lists.Count; i++ )
			{
				var list = lists[i];
				if ( !list.IsUnsubmitted )
				{
					lists[kept++] = list;
					continue;
				}
				if ( list.Frame == FrameNumber ) ListsCarried++;
				carried.Add( list );
			}
			lists.RemoveRange( kept, lists.Count - kept );
		}

		if ( carried.Count > 0 && !warnedCarried )
		{
			warnedCarried = true;
			message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.ListCarried", $"Frame {FrameNumber} closed before '{carried[0].Name}' was submitted; it will go with the frame when it is submitted. Start frames before recording into them." ) );
		}
	}

	/// <summary>
	/// Free upload pages kept past what the last window of frames used at most (<see cref="TrimSpares"/>): a 4 MiB spare.
	/// </summary>
	internal const int KeptFreeUploadPages = 1;

	/// <summary>
	/// How many more free pages of a size the trim keeps, at most, after pages it freed had to be made again: a frame that
	/// needs a page or two more every few seconds (a window's text changing) otherwise has one made again after each trim.
	/// </summary>
	internal const int MaxExtraFreeUploadPages = 4;

	/// <summary>
	/// Free pages of each size kept past <see cref="KeptFreeUploadPages"/>, for pages trimmed and made again
	/// (<see cref="MaxExtraFreeUploadPages"/>); one fewer after each <see cref="ExtraFreeUploadPagesQuietTrims"/> trims in a row
	/// that made none of the size.
	/// </summary>
	internal readonly int[] ExtraFreeUploadPages = new int[3];

	/// <summary>
	/// Trims in a row that made no page of a size before it keeps one fewer extra (<see cref="ExtraFreeUploadPages"/>): each map
	/// load made again pages the menu's trims had freed, so every load kept one more of each size for good (Construct, five
	/// loads: 26 MiB of spare pages at the menu). A frame that needs more every few seconds makes them within a trim or two.
	/// </summary>
	internal const int ExtraFreeUploadPagesQuietTrims = 4;

	// Pages made of each size when the last trim looked, and trims in a row since that made none
	readonly long[] madeAtTrim = new long[3];
	readonly int[] quietTrims = new int[3];

	/// <summary>Pages of each size made because none was free, from any thread (<see cref="CommandList"/>'s page misses).</summary>
	internal readonly long[] UploadPagesMadeBySize = new long[3];

	/// <summary>Pages of each size lists took, free or made, from any thread.</summary>
	internal readonly long[] UploadPagesTakenBySize = new long[3];

	// Free pages of each size when the last frame started, and pages taken by then
	readonly int[] freeAtFrameStart = new int[3];
	readonly long[] takenAtFrameStart = new long[3];

	// Pages made of each size when the trim last freed some of it (-1: it hasn't since they were looked at)
	readonly long[] madeWhenTrimmed = [-1, -1, -1];

	/// <summary>Free upload pages of every size, for tests.</summary>
	internal int FreePageCount => FreePages[0].Count + FreePages[1].Count + FreePages[2].Count;

	/// <summary>Frames a free upload page has to go unused before it's freed.</summary>
	internal const ulong UploadPageIdleFrames = 300;

	/// <summary>Spare command lists of each queue kept however few frames use.</summary>
	internal const int KeptFreeCommandLists = 16;

	readonly int[] freePagesLow = [int.MaxValue, int.MaxValue, int.MaxValue];
	readonly List<UploadPage> trimPages = new();
	readonly int[] freeListsLow = [int.MaxValue, int.MaxValue];
	int freeDescriptorPoolsLow = int.MaxValue;
	ulong trimFrom;
	long trimFromTicks;

	/// <summary>
	/// Free spare upload pages, command lists and descriptor pools that stayed unused for <see cref="UploadPageIdleFrames"/> frames, past
	/// <see cref="KeptFreeUploadPages"/> and <see cref="KeptFreeCommandLists"/>: a load's uploads take hundreds of pages
	/// (Construct's held 1.4 GB of mapped memory from then on), and a map's frames take over a hundred lists, whose command
	/// pools keep the driver's command memory (Construct's held ~370 MB of video memory in the menu after it); steady
	/// frames take a few. The pages freed are those in the emptiest memory blocks, so blocks drain rather than each keeping
	/// a page or two (Construct had 100 MiB of 4 MiB holes in upload blocks). Command lists and descriptor pools go by a
	/// longer window of their own (<see cref="CommandListSpareSeconds"/>).
	/// </summary>
	void TrimSpares()
	{
		for ( int i = 0; i < ListsFreedPerFrame && listsToFree.TryDequeue( out var spare ); i++ ) spare.Destroy();
		TrimBigPages();
		// The spare pages of each size: what was free when the last frame started less what lists took since (a frame's own
		// pages aren't taken yet when it starts, so the free count alone overstates the spare by a frame's worth)
		for ( int c = 0; c < FreePages.Length; c++ )
		{
			var taken = Volatile.Read( ref UploadPagesTakenBySize[c] );
			var spare = freeAtFrameStart[c] - (int)(taken - takenAtFrameStart[c]);
			takenAtFrameStart[c] = taken;
			freeAtFrameStart[c] = FreePages[c].Count;
			freePagesLow[c] = Math.Min( freePagesLow[c], Math.Min( spare, freeAtFrameStart[c] ) );
		}

		if ( FrameNumber - listTrimFrom >= UploadPageIdleFrames && ListsKeptLongEnough() )
		{
			TrimSpareLists();
			TrimSpareDescriptorPools();
		}
		if ( FrameNumber - trimFrom < UploadPageIdleFrames || !Allocator.KeptLongEnough( trimFromTicks ) ) return;

		for ( int c = 0; c < FreePages.Length; c++ )
		{
			// Pages of this size made again since the last trim freed some: keep one more from now on
			var made = Volatile.Read( ref UploadPagesMadeBySize[c] );
			if ( madeWhenTrimmed[c] >= 0 && made > madeWhenTrimmed[c] )
			{
				ExtraFreeUploadPages[c] = Math.Min( ExtraFreeUploadPages[c] + 1, MaxExtraFreeUploadPages );
				madeWhenTrimmed[c] = -1;
			}

			// None of this size made for a while (a map's load is over): keep one fewer extra
			quietTrims[c] = made == madeAtTrim[c] ? quietTrims[c] + 1 : 0;
			madeAtTrim[c] = made;
			if ( quietTrims[c] >= ExtraFreeUploadPagesQuietTrims && ExtraFreeUploadPages[c] > 0 )
			{
				ExtraFreeUploadPages[c]--;
				quietTrims[c] = 0;
			}

			var excess = freePagesLow[c] - KeptFreeUploadPages - ExtraFreeUploadPages[c];
			freePagesLow[c] = int.MaxValue;
			if ( excess <= 0 ) continue;
			madeWhenTrimmed[c] = made;

			trimPages.Clear();
			FreePages[c].TakeExcess( excess, KeptFreeUploadPages + ExtraFreeUploadPages[c], trimPages );
			foreach ( var page in trimPages ) DestroyPage( page );

			trimPages.Clear();
		}

		FreeLonePages();
		trimFrom = FrameNumber;
		trimFromTicks = System.Diagnostics.Stopwatch.GetTimestamp();
	}

	// FreeLonePages': the spare pages, and each shared block they're in with their bytes and largest there
	readonly List<UploadPage> lonePages = new();
	readonly Dictionary<Memory.MemoryBlock, (ulong Bytes, ulong Largest)> pagesInBlocks = new();

	/// <summary>Bytes of upload pages, spare or in use, in each shared block that holds any (<see cref="FreeLonePages"/>).</summary>
	readonly System.Collections.Concurrent.ConcurrentDictionary<Memory.MemoryBlock, long> pageBytesInBlocks = new();

	/// <summary>A page of <paramref name="bytes"/> was made in <paramref name="block"/> (negative: destroyed). Any thread.</summary>
	internal void CountPage( Memory.MemoryBlock block, long bytes )
	{
		if ( block is null || block.Dedicated ) return;
		var now = pageBytesInBlocks.AddOrUpdate( block, static ( _, add ) => add, static ( _, held, add ) => held + add, bytes );
		if ( now <= 0 ) pageBytesInBlocks.TryRemove( new KeyValuePair<Memory.MemoryBlock, long>( block, now ) );
	}

	/// <summary>
	/// Free the spare upload pages in the emptiest shared block that holds nothing but pages, when it's at most a quarter
	/// full and the kind's other blocks have room for them (<see cref="Memory.MemoryAllocator.PagesMayMove"/>): the next
	/// pages lists need are made in that room, those in use there go at later trims, and the block, emptied, goes back.
	/// Pages sat wherever they were made: with Construct loaded, nine 256 KiB pages kept a 16 MiB upload block while another
	/// had room for them. A block that holds something else as well is left alone, as it wouldn't empty. Part of
	/// <see cref="TrimSpares"/>.
	/// </summary>
	void FreeLonePages()
	{
		lonePages.Clear();
		pagesInBlocks.Clear();
		foreach ( var pool in FreePages ) pool.Snapshot( lonePages );

		foreach ( var page in lonePages )
		{
			if ( page.Block is not { Dedicated: false } block ) continue;
			pagesInBlocks.TryGetValue( block, out var held );
			pagesInBlocks[block] = (held.Bytes + (ulong)page.Size, Math.Max( held.Largest, (ulong)page.Size ));
		}

		// The emptiest block of pages alone that may give its spares up
		Memory.MemoryBlock emptiest = null;
		ulong emptiestUsed = ulong.MaxValue;
		foreach ( var (block, held) in pagesInBlocks )
		{
			if ( !pageBytesInBlocks.TryGetValue( block, out var pages ) ) continue;
			if ( Allocator.PagesMayMove( block, (ulong)pages, held.Bytes, held.Largest ) is { } used && used < emptiestUsed )
			{
				emptiest = block;
				emptiestUsed = used;
			}
		}

		lonePages.Clear();
		if ( emptiest is not null )
			foreach ( var pool in FreePages ) pool.TakeBlock( emptiest, lonePages );
		foreach ( var page in lonePages )
		{

			// Made again in the other blocks' room: not pages the trim freed too soon (ExtraFreeUploadPages)
			if ( madeWhenTrimmed[page.Class] >= 0 ) madeWhenTrimmed[page.Class]++;
			DestroyPage( page );
			LonePagesFreed++;
		}

		lonePages.Clear();
		pagesInBlocks.Clear();
	}

	/// <summary>Spare upload pages freed to be made again in fuller blocks (<see cref="FreeLonePages"/>), for tests.</summary>
	internal int LonePagesFreed { get; private set; }

	/// <summary>
	/// Seconds spare command lists have to go unused, as well as <see cref="UploadPageIdleFrames"/> frames, before they're
	/// freed (when the allocator goes by time, <see cref="Memory.MemoryAllocator.SpareSeconds"/>): a view that comes and goes
	/// every few seconds (a water body's refraction) takes a few dozen lists more while it draws, and lists freed between had
	/// to be made and their pools grown again each time it came back.
	/// </summary>
	internal double CommandListSpareSeconds { get; set; } = 30;

	ulong listTrimFrom;
	long listTrimFromTicks;

	// Spare lists taken out to be freed, a few each frame: a load's sixty-odd lists destroyed at once took 33 ms of one
	// frame while the window was captured (0.3-0.5 ms each)
	readonly Queue<CommandList> listsToFree = new();
	internal const int ListsFreedPerFrame = 2;

	/// <summary>Spare lists taken out to be freed and not yet destroyed, for tests.</summary>
	internal int ListsWaitingToBeFreed => listsToFree.Count;

	bool ListsKeptLongEnough() => Allocator.SpareSeconds <= 0 || System.Diagnostics.Stopwatch.GetElapsedTime( listTrimFromTicks ).TotalSeconds >= CommandListSpareSeconds;

	/// <summary>Free the spare command lists every frame in the window left unused, past <see cref="KeptFreeCommandLists"/> (<see cref="TrimSpares"/>).</summary>
	void TrimSpareLists()
	{
		// A spare list's frame has finished: its command pool and descriptor pool can go at once
		for ( int q = 0; q < freeLists.Length; q++ )
		{
			int freed = 0;
			for ( int i = KeptFreeCommandLists; i < freeListsLow[q] && freeLists[q].TryTake( out var list ); i++ )
			{
				listsToFree.Enqueue( list );
				freed++;
			}

			freeListsLow[q] = int.MaxValue;
			if ( freed == 0 ) continue;
			commandListsFreed += freed;

			// The demand dropped by as many lists as are kept or more (a load's or a busy stretch's end): the spares kept still
			// hold what those frames grew their pools to. A smaller drop (a view that comes and goes) leaves their memory: steady
			// frames take them next, and each would grow its pool again while it records (a whole frame's recording 3-4x slower)
			if ( freed < KeptFreeCommandLists ) continue;
			int kept = 0;
			while ( kept < keptLists.Length && freeLists[q].TryTake( out var list ) ) keptLists[kept++] = list;
			commandMemoryReleases += kept;
			for ( int i = 0; i < kept; i++ )
			{
				keptLists[i].ReleaseCommandMemory();
				freeLists[q].Add( keptLists[i] );
				keptLists[i] = null;
			}
		}

		listTrimFrom = FrameNumber;
		listTrimFromTicks = System.Diagnostics.Stopwatch.GetTimestamp();
	}

	void TrimSpareDescriptorPools()
	{
		for ( int i = DescriptorPoolsLow; i < freeDescriptorPoolsLow && TryTakeDescriptorPool( out var pool ); i++ )
			Vk.vkDestroyDescriptorPool( Vk.Device, pool, null );
		freeDescriptorPoolsLow = int.MaxValue;
	}

	readonly CommandList[] keptLists = new CommandList[KeptFreeCommandLists];

	int commandListsFreed;

	/// <summary>Spare command lists freed for going unused, for tests and reports.</summary>
	public int CommandListsFreed => commandListsFreed;

	int commandMemoryReleases;

	/// <summary>Spare command lists whose pools gave their command memory back (<see cref="TrimSpares"/>), for tests.</summary>
	internal int CommandMemoryReleases => commandMemoryReleases;

	/// <summary>Spare command lists of a queue, for tests.</summary>
	internal int FreeCommandLists( QueueType queue ) => freeLists[(int)queue].Count;

	/// <summary>
	/// A command list to record into. Pass it to <see cref="Submit"/> or <see cref="SubmitLater"/> when done, or call
	/// <see cref="CommandList.Discard"/> to give it up. The list is then recycled once its frame has finished on the GPU.
	/// </summary>
	public CommandList BeginCommandList( QueueType queue = QueueType.Graphics, string name = null ) => BeginList( queue, name, gate: true );

	/// <summary>
	/// <see cref="BeginCommandList(QueueType, string)"/>; a list made under a queue's submit lock (scope pairing) doesn't
	/// take the gate (<see cref="EnterGate"/>): a move takes that lock to send everything first, and would wait on it.
	/// </summary>
	CommandList BeginList( QueueType queue, string name, bool gate, bool carryFrom = false, bool carryInto = false )
	{
		if ( queue == QueueType.Compute && !Capabilities.AsyncCompute ) queue = QueueType.Graphics;

		if ( !freeLists[(int)queue].TryTake( out var list ) ) list = new CommandList( this, QueueFor( queue ), queue );

		try
		{
			list.Begin( name, gate, carryFrom, carryInto );
		}
		catch
		{
			list.Destroy();
			throw;
		}

		// Not while another thread switches frames (BeginFrame): in the frame and with the frame number it's recycled by
		lock ( frameSwitch )
		{
			list.Frame = FrameNumber;
			lock ( frame.Lists ) frame.Lists.Add( list );
		}
		return list;
	}

	/// <summary>
	/// Whether an image <see cref="SwapChain.Acquire"/> returned is acquired already, its semaphore signalled: KosmicKrisp's
	/// acquire returns once the layer's drawable is in hand. Elsewhere it may still be in use when acquire returns.
	/// </summary>
	static bool AcquireDoneOnReturn => OperatingSystem.IsMacOS();

	/// <summary>Called with the other queue's timeline semaphore and value each time a submission waits for that queue.</summary>
	internal Action<ulong, ulong> QueueWaitForTests { get; set; }

	/// <summary>
	/// Submit a recorded command list to its queue, after the work in <paramref name="waits"/> (on any queue). With a
	/// swap chain, it also waits for the image <see cref="SwapChain.Acquire"/> returned and lets it be presented. Returns
	/// the point on the queue's timeline that's reached when it's done.
	/// </summary>
	public SyncPoint Submit( CommandList list, ReadOnlySpan<SyncPoint> waits = default, SwapChain swapChain = null )
	{
		if ( list.Owner != this ) throw new ArgumentException( "This command list belongs to another device", nameof( list ) );
		var queue = QueueFor( list.Queue );

		// Waits on the list's own queue are ordered by barriers, so only the other queue's latest is waited for, and the
		// acquired image's semaphore: two at most however many points are given
		var waitInfos = stackalloc VkSemaphoreSubmitInfo[2];
		var waitCount = 0u;
		var acquireReady = AcquireDoneOnReturn;

		try
		{
			if ( swapChain is not null )
			{
				if ( swapChain.Owner != this ) throw new ArgumentException( "This swap chain belongs to another device", nameof( swapChain ) );
				if ( list.Queue != QueueType.Graphics ) throw new ArgumentException( "Swap chain images are submitted on the graphics queue", nameof( list ) );
				if ( !swapChain.HasImage ) throw new InvalidOperationException( "The swap chain has no acquired image to submit for" );
				if ( !acquireReady && swapChain.WaitsForImages && swapChain.SubmitsForImage == 0 )
				{
					swapChain.WaitForAcquired();
					acquireReady = true;
				}
			}

			DeviceQueue from = null;
			var latest = 0ul;
			foreach ( var wait in waits )
			{
				if ( !wait.IsValid ) continue;
				var other = PointQueue( wait );
				if ( other == queue && wait.Value > other.Submitted ) throw UnknownPoint( wait );
				if ( other == queue || wait.Value <= latest ) continue;
				from = other;
				latest = wait.Value;
			}

			if ( from is not null )
			{
				// What it waits for has to reach the GPU first
				if ( latest > Volatile.Read( ref from.Flushed ) ) Flush( from );
				if ( latest > Volatile.Read( ref from.Flushed ) ) throw UnknownPoint( new SyncPoint( from.Type, latest ) );
				waitInfos[waitCount++] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = from.Timeline, value = latest, stageMask = Vulkan.Vk.Stage2AllCommands };
				QueueWaitForTests?.Invoke( from.Timeline, latest );
			}
		}
		catch
		{
			list.Discard();
			throw;
		}

		var signals = stackalloc VkSemaphoreSubmitInfo[2];
		var signalCount = 1u;

		SyncPoint point;
		DeviceMessage? diagnostic;
		lock ( queue.SubmitLock )
		{
			// Nothing about the queue, the swap chain or the list's layouts changes until Vulkan has taken the submission: a
			// failed one leaves them as they were, with what was held still held, and the list's gate is let go either way
			var value = 0ul;
			var pendingBefore = -1;
			var suspendedBefore = queue.Suspended;
			var accepted = false;
			try
			{
				list.EndForSubmit();
				ThrowIfLost( "vkQueueSubmit2" );

				// The image already has an acquire wait and a signal reserved for presentation. Do not let
				// another buffer write it after that signal.
				if ( swapChain is not null && swapChain.SubmitsForImage > 0 )
				{
					swapChain.RepeatedSubmits++;
					RememberEvent( "repeated submission for a swap chain image:", swapChain.SubmitsForImage );
					throw new InvalidOperationException( "The acquired swap chain image was already submitted" );
				}

				// Other queues' work this one waits for, before the swap chain's acquire joins the waits
				var queueWaits = waitCount;
				if ( swapChain is not null )
				{
					if ( !swapChain.HasImage ) throw new InvalidOperationException( "The swap chain has no acquired image to submit for" );
					RememberEvent( "submitting for a swap chain image, list marker slot:", list.MarkerSlot );
					waitInfos[waitCount++] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = swapChain.AcquireSemaphoreHandle, stageMask = Vulkan.Vk.Stage2AllCommands };
					signals[signalCount++] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = swapChain.PresentSemaphore, stageMask = Vulkan.Vk.Stage2AllCommands };
				}

				// Lists waiting to go with this one go first, in one submission, unless this one waits: its waits are its own. Then
				// they go as a submission of their own in the same call, signalling the value the last of them took (as FlushLocked
				// would). They stay in the queue's pending lists until the call succeeds. Waiting for an acquire that's already done costs
				// them nothing, and a submission fewer saves the GPU the gap between two (~0.1 ms a frame on an M5 Pro)
				var heldCount = 0;
				var heldValue = 0ul;
				VkCommandBufferSubmitInfo* held = null;
				if ( queueWaits > 0 || swapChain is not null && !acquireReady )
				{
					if ( queue.Pending.Count > 0 && !IsLost )
					{
						// A scope the last held list left suspended ends with them
						if ( queue.Suspended is { } open )
						{
							queue.Pending.Add( ScopeList( queue, open.SuspendedTargets, Vulkan.Vk.RenderingResuming ).Handle );
							queue.Suspended = null;
							suspendedBefore = null;
						}

						VkCommandBufferSubmitInfo* heldBuffers = stackalloc VkCommandBufferSubmitInfo[queue.Pending.Count];
						held = heldBuffers;
						heldCount = queue.Pending.Count;
						for ( int i = 0; i < heldCount; i++ ) held[i] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = queue.Pending[i] };
						heldValue = queue.Submitted;
					}
					else FlushLocked( queue );
				}

				pendingBefore = queue.Pending.Count;
				PairScopes( queue, list );

				value = queue.Next();
				signals[0] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = queue.Timeline, value = value, stageMask = Vulkan.Vk.Stage2AllCommands };

				// A scope it leaves suspended ends in this submission: nothing after it can resume it
				var ending = list.EndsSuspended ? ScopeList( queue, list.SuspendedTargets, Vulkan.Vk.RenderingResuming ) : null;
				var before = queue.Pending.Count - heldCount;
				var count = before + (ending is null ? 1 : 2);
				var commandBuffers = stackalloc VkCommandBufferSubmitInfo[count];
				for ( int i = 0; i < before; i++ ) commandBuffers[i] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = queue.Pending[heldCount + i] };
				commandBuffers[before] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = list.Handle };
				if ( ending is not null ) commandBuffers[count - 1] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = ending.Handle };

				var publication = ResourcePublicationWait( queue, out var publicationWait );
				if ( publication != 0 && heldCount == 0 )
				{
					uint i = 0;
					while ( i < waitCount && waitInfos[i].semaphore != publicationWait.semaphore ) i++;
					if ( i == waitCount ) waitInfos[waitCount++] = publicationWait;
					else waitInfos[i].value = Math.Max( waitInfos[i].value, publication );
				}

				var submit = new VkSubmitInfo2
				{
					sType = VkStructureType.SubmitInfo2,
					waitSemaphoreInfoCount = waitCount,
					pWaitSemaphoreInfos = waitInfos,
					commandBufferInfoCount = (uint)count,
					pCommandBufferInfos = commandBuffers,
					signalSemaphoreInfoCount = signalCount,
					pSignalSemaphoreInfos = signals,
				};

				var submits = stackalloc VkSubmitInfo2[2];
				var submitCount = 0u;
				var heldSignal = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = queue.Timeline, value = heldValue, stageMask = Vulkan.Vk.Stage2AllCommands };
				if ( heldCount > 0 )
				{
					submits[submitCount++] = new VkSubmitInfo2
					{
						sType = VkStructureType.SubmitInfo2,
						waitSemaphoreInfoCount = publication != 0 ? 1u : 0u,
						pWaitSemaphoreInfos = &publicationWait,
						commandBufferInfoCount = (uint)heldCount,
						pCommandBufferInfos = held,
						signalSemaphoreInfoCount = 1,
						pSignalSemaphoreInfos = &heldSignal,
					};
				}

				submits[submitCount++] = submit;
				using ( InCall( "vkQueueSubmit2"u8 ) ) Check( QueueSubmit( queue, submitCount, submits ), "vkQueueSubmit2", queue.Type );
				accepted = true;
				if ( publication != 0 ) Interlocked.CompareExchange( ref ResourcePublicationValue( queue ), 0, publication );

				// Vulkan has it: the list says so at once, so a failure after this (a profiler's zone, say) is never taken
				// for one before it, which would free what the GPU is about to use
				point = new SyncPoint( list.Queue, value ) { Owner = this };
				list.Submitted = point;
				queue.Pending.Clear();
				FinishPendingMarkers( queue, submitted: true );
				MarkerListSubmitted( list.MarkerSlot, queue.Type );
				Interlocked.Increment( ref submissions );
				if ( swapChain is not null )
				{
					swapChain.SubmitsForImage++;
					swapChain.AcquireWaited( point );
				}

				try
				{
					Remember( queue, value, list, before );
					diagnostic = ApplySubmittedLayouts( list );
				}
				finally
				{
					queue.Commit( value );
					Volatile.Write( ref queue.Flushed, value );
					list.ReportSubmission( point );
				}
				Counters?.ListSubmitted( list );
			}
			catch when ( !accepted )
			{
				// Back as it was: the scope pairing for this list goes, the value it took is given back, and what was held stays
				// held for the next submission (or is dropped with it if the device is lost)
				if ( pendingBefore >= 0 )
				{
					queue.Pending.RemoveRange( pendingBefore, queue.Pending.Count - pendingBefore );
					queue.Suspended = suspendedBefore;
				}

				if ( value != 0 ) queue.GiveBack( value );
				list.Discard();
				throw;
			}
			finally
			{
				list.LeaveGate();
			}
		}
		NotifySubmittedLayout( diagnostic );
		AfterNativeSubmitForTests?.Invoke( point );
		return point;
	}

	/// <summary>
	/// <c>vkQueueSubmit2</c>, or the failure <see cref="FailSubmitsForTests"/> gives in its place.
	/// </summary>
	VkResult QueueSubmit( DeviceQueue queue, uint count, VkSubmitInfo2* submits )
	{
		var failure = FailSubmitsForTests;
		if ( failure != VkResult.Success ) return failure;
		lock ( queue.HandleLock ) return Vk.vkQueueSubmit2( queue.Handle, count, submits, 0 );
	}

	/// <summary>A result <see cref="Submit"/> takes in place of calling <c>vkQueueSubmit2</c> while it isn't success, for the tests.</summary>
	internal VkResult FailSubmitsForTests { get; set; }

	/// <summary>Can throw after a native submit has committed its completion point, for the tests.</summary>
	internal Action<SyncPoint> AfterNativeSubmitForTests { get; set; }

	/// <summary>
	/// Submit a recorded command list to go to the GPU with the next submission to its queue, in the same
	/// <c>vkQueueSubmit</c>: one submission of many lists runs without the drain and cache flush between submissions. It's
	/// ordered after everything submitted before it like any other. It reaches the GPU with the next <see cref="Submit"/>
	/// or <see cref="Flush()"/>, or when anything waits for it (<see cref="Wait"/>, <see cref="WaitIdle"/>,
	/// <see cref="BeginFrame"/>, a submission on another queue). Returns the point reached when it's done.
	/// </summary>
	public SyncPoint SubmitLater( CommandList list )
	{
		if ( list.Owner != this ) throw new ArgumentException( "This command list belongs to another device", nameof( list ) );
		var queue = QueueFor( list.Queue );
		SyncPoint point;
		DeviceMessage? diagnostic;
		lock ( queue.SubmitLock )
		{
			var pending = queue.Pending.Count;
			var pendingMarkers = queue.PendingMarkers.Count;
			var suspended = queue.Suspended;
			var value = 0ul;
			try
			{
				ThrowIfLost( "SubmitLater" );
				list.EndForSubmit();
				PairScopes( queue, list );
				value = queue.Next();
				queue.Pending.Add( list.Handle );
				if ( list.MarkerSlot >= 0 ) queue.PendingMarkers.Add( list.MarkerSlot );
				queue.Suspended = list.EndsSuspended ? list : null;
				diagnostic = ApplySubmittedLayouts( list );
			}
			catch
			{
				queue.Pending.RemoveRange( pending, queue.Pending.Count - pending );
				queue.PendingMarkers.RemoveRange( pendingMarkers, queue.PendingMarkers.Count - pendingMarkers );
				queue.Suspended = suspended;
				if ( value != 0 ) queue.GiveBack( value );
				list.Discard();
				throw;
			}
			point = new SyncPoint( list.Queue, value ) { Owner = this };
			list.Submitted = point;
			queue.Commit( value );
			MarkerListHeld( list.MarkerSlot, true );
			list.LeaveGate();
			list.ReportSubmission( point );
			Counters?.ListSubmitted( list );
			Remember( queue, value, list, -1 );
		}
		NotifySubmittedLayout( diagnostic );
		return point;
	}

	// A validation sink isn't part of Vulkan submission and cannot revoke an accepted list.
	void NotifySubmittedLayout( DeviceMessage? diagnostic )
	{
		if ( diagnostic is not { } warning ) return;
		try { message?.Invoke( warning ); }
		catch ( Exception e ) { Debug.WriteLine( e ); }
	}

	/// <summary>
	/// Before <paramref name="list"/> goes after the pending lists (with <see cref="DeviceQueue.SubmitLock"/> held): a
	/// rendering scope the last one left suspended that this one doesn't resume with matching rendering info is ended, and
	/// a scope this one resumes that nothing left suspended is begun, each by a list of its own between them.
	/// </summary>
	void PairScopes( DeviceQueue queue, CommandList list )
	{
		var open = queue.Suspended;
		queue.Suspended = null;
		if ( open is not null && !(list.StartsResumed && open.SuspendedTargets.Matches( list.ResumedTargets )) )
		{
			queue.Pending.Add( ScopeList( queue, open.SuspendedTargets, Vulkan.Vk.RenderingResuming ).Handle );
			open = null;
		}

		if ( list.StartsResumed && open is null ) queue.Pending.Add( ScopeList( queue, list.ResumedTargets, Vulkan.Vk.RenderingSuspending ).Handle );
	}

	/// <summary>A list holding one empty rendering scope on <paramref name="targets"/>, to pair suspended and resumed scopes.</summary>
	CommandList ScopeList( DeviceQueue queue, RenderingTargets targets, uint flags )
	{
		var list = BeginList( queue.Type, "Rendering scope pairing", gate: false );
		try
		{
			list.RecordScope( targets, flags );
		}
		catch
		{
			list.Discard();
			throw;
		}
		list.EndForSubmit();
		Interlocked.Increment( ref scopePairings );
		lock ( recentSubmissions ) Tally( list );
		return list;
	}

	/// <summary>
	/// Lists added between submitted ones to end a rendering scope left suspended that the next didn't resume, or to begin one
	/// it resumed that nothing left suspended (<see cref="RenderingFlags"/>). For profiling and tests: each costs an empty
	/// render pass on the GPU.
	/// </summary>
	public long ScopePairings => Interlocked.Read( ref scopePairings );

	long scopePairings;

	/// <summary>Submit every list <see cref="SubmitLater"/> is holding, on every queue.</summary>
	public void Flush()
	{
		Flush( graphicsQueue );
		if ( computeQueue != graphicsQueue ) Flush( computeQueue );
	}

	void Flush( DeviceQueue queue )
	{
		lock ( queue.SubmitLock ) FlushLocked( queue );
	}

	void FlushLocked( DeviceQueue queue )
	{
		if ( queue.Pending.Count == 0 ) return;

		// Nothing reaches a lost device: what was held is dropped, its lists recycled with their frame
		if ( IsLost )
		{
			queue.Pending.Clear();
			FinishPendingMarkers( queue, submitted: false );
			queue.Suspended = null;
			queue.Commit( queue.Flushed );
			return;
		}

		// A scope the last list left suspended ends in this submission
		if ( queue.Suspended is { } open )
		{
			queue.Pending.Add( ScopeList( queue, open.SuspendedTargets, Vulkan.Vk.RenderingResuming ).Handle );
			queue.Suspended = null;
		}

		// The lists took values up to the queue's last; signalling it reaches all of them
		var value = queue.Submitted;
		var signal = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = queue.Timeline, value = value, stageMask = Vulkan.Vk.Stage2AllCommands };
		var count = queue.Pending.Count;
		var commandBuffers = stackalloc VkCommandBufferSubmitInfo[count];
		for ( int i = 0; i < count; i++ ) commandBuffers[i] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = queue.Pending[i] };
		var publication = ResourcePublicationWait( queue, out var publicationWait );

		var submit = new VkSubmitInfo2
		{
			sType = VkStructureType.SubmitInfo2,
			waitSemaphoreInfoCount = publication != 0 ? 1u : 0u,
			pWaitSemaphoreInfos = &publicationWait,
			commandBufferInfoCount = (uint)count,
			pCommandBufferInfos = commandBuffers,
			signalSemaphoreInfoCount = 1,
			pSignalSemaphoreInfos = &signal,
		};

		using ( InCall( "vkQueueSubmit2"u8 ) )
		{
			VkResult result;
			lock ( queue.HandleLock ) result = Vk.vkQueueSubmit2( queue.Handle, 1, &submit, 0 );
			Check( result, "vkQueueSubmit2", queue.Type );
		}
		if ( publication != 0 ) Interlocked.CompareExchange( ref ResourcePublicationValue( queue ), 0, publication );
		Interlocked.Increment( ref submissions );
		queue.Pending.Clear();
		FinishPendingMarkers( queue, submitted: true );
		Volatile.Write( ref queue.Flushed, value );
	}

	// A published resource may have been written on either queue. The next submission on the other queue waits
	// for that write; subsequent submissions inherit the dependency by queue order.
	ulong graphicsWaitForResource, computeWaitForResource;

	void PublishQueueResourceWrites( SyncPoint point )
	{
		if ( point.IsValid && computeQueue != graphicsQueue ) Volatile.Write( ref ResourcePublicationValue( point.Queue == QueueType.Compute ? graphicsQueue : computeQueue ), point.Value );
	}

	ref ulong ResourcePublicationValue( DeviceQueue queue ) => ref (queue.Type == QueueType.Compute ? ref computeWaitForResource : ref graphicsWaitForResource);

	ulong ResourcePublicationWait( DeviceQueue queue, out VkSemaphoreSubmitInfo wait )
	{
		var value = Volatile.Read( ref ResourcePublicationValue( queue ) );
		wait = new VkSemaphoreSubmitInfo
		{
			sType = VkStructureType.SemaphoreSubmitInfo,
			semaphore = queue.Type == QueueType.Compute ? graphicsQueue.Timeline : computeQueue.Timeline,
			value = value,
			stageMask = Vulkan.Vk.Stage2AllCommands,
		};
		return value;
	}

	// The last lists submitted, for what was in flight when the device is lost (DescribeRecentSubmissions)
	readonly (QueueType Queue, ulong Value, string Name, int HeldBefore, long Ticks, int Markers)[] recentSubmissions = new (QueueType, ulong, string, int, long, int)[1024];
	int recentNext;

	/// <summary>The latest submissions a loss report lists, after those around the first not finished.</summary>
	const int RecentSubmissionsShown = 48;

	/// <summary>
	/// Note something that isn't a submission among them (an acquire, a present, a frame starting), for loss reports: it's
	/// listed after the submissions made before it. <paramref name="what"/> is a constant, so nothing is made each frame.
	/// </summary>
	internal void RememberEvent( string what, long detail )
	{
		lock ( recentSubmissions )
		{
			recentSubmissions[recentNext] = (QueueType.Graphics, graphicsQueue.Submitted, what, -2, Stopwatch.GetTimestamp(), (int)detail);
			recentNext = (recentNext + 1) % recentSubmissions.Length;
		}
	}

	void Remember( DeviceQueue queue, ulong value, CommandList list, int heldBefore )
	{
		lock ( recentSubmissions )
		{
			recentSubmissions[recentNext] = (queue.Type, value, list.Name, heldBefore, Stopwatch.GetTimestamp(), list.MarkerSlot);
			recentNext = (recentNext + 1) % recentSubmissions.Length;
			list.SubmitOrder = ++submitOrder;
			Tally( list );
		}
	}

	void FinishPendingMarkers( DeviceQueue queue, bool submitted )
	{
		foreach ( var slot in queue.PendingMarkers )
		{
			if ( submitted ) MarkerListSubmitted( slot, queue.Type );
			else MarkerListHeld( slot, false );
		}
		queue.PendingMarkers.Clear();
	}

	/// <summary>
	/// What the lists submitted so far recorded, added up (<see cref="CommandList.Counts"/>): lists, rendering scopes begun
	/// (resumed ones included), barrier calls, those that wait for every stage, and resumed scopes. For profiling: take the
	/// difference over a run of frames.
	/// </summary>
	public (long Lists, long Scopes, long Barriers, long FullBarriers, long Resumed) Recorded
	{
		get { lock ( recentSubmissions ) return recorded; }
	}

	(long Lists, long Scopes, long Barriers, long FullBarriers, long Resumed) recorded;

	/// <summary>What the barrier calls of the lists submitted so far held, added up (<see cref="CommandList.BarrierDetail"/>).</summary>
	public BarrierCounts RecordedBarriers
	{
		get { lock ( recentSubmissions ) return recordedBarriers; }
	}

	BarrierCounts recordedBarriers;
	long submitOrder;

	void Tally( CommandList list )
	{
		var c = list.Counts;
		recorded = (recorded.Lists + 1, recorded.Scopes + c.Scopes, recorded.Barriers + c.Barriers, recorded.FullBarriers + c.FullBarriers, recorded.Resumed + c.Resumed);
		recordedBarriers.Add( list.BarrierDetail );
		if ( TimesBarriers ) System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( barriersByList, list.Name ?? "", out _ ).Add( list.BarrierDetail );
	}

	readonly Dictionary<string, BarrierCounts> barriersByList = new();

	/// <summary>
	/// What the barrier calls of the lists submitted while <see cref="TimesBarriers"/> held, added up by list name, and start
	/// again.
	/// </summary>
	public Dictionary<string, BarrierCounts> TakeBarriersByList()
	{
		lock ( recentSubmissions )
		{
			var taken = new Dictionary<string, BarrierCounts>( barriersByList );
			barriersByList.Clear();
			return taken;
		}
	}

	/// <summary>
	/// Whether command lists time their barrier calls (<see cref="BarrierTicks"/>): recording the call and counting it, on
	/// whichever thread records the list.
	/// </summary>
	public bool TimesBarriers { get; set; }

	long barrierTicks;

	/// <summary><see cref="System.Diagnostics.Stopwatch"/> ticks spent in barrier calls while <see cref="TimesBarriers"/>.</summary>
	public long BarrierTicks => Interlocked.Read( ref barrierTicks );

	internal void AddBarrierTicks( long ticks ) => Interlocked.Add( ref barrierTicks, ticks );

	/// <summary>
	/// For after the device is lost: the driver's fault report (only valid then), the process's memory use
	/// (<see cref="DescribeMemory"/>), each queue's timeline, then the last lists submitted, oldest first, each with its
	/// queue, timeline value, when it was submitted (a list held for one submission is "held"; one submitted directly says
	/// how many held lists went with it), whether the timeline had passed it when last read before the loss, and with
	/// <see cref="DeviceOptions.ProgressMarkers"/> how far the GPU got in it. A timeline read after the loss can't be
	/// trusted: drivers may signal everything pending.
	/// </summary>
	public string DescribeRecentSubmissions()
	{
		var text = new System.Text.StringBuilder();
		DescribeFault( text );
		text.Append( $"memory: {DescribeMemory()}; " );
		var seen = new Dictionary<QueueType, ulong>();
		foreach ( var queue in (DeviceQueue[])[graphicsQueue, computeQueue] )
		{
			seen[queue.Type] = queue.CompletedSeen;
			string now;
			try { now = IsLost ? "unknown" : queue.Completed.ToString(); } catch ( GpuException ) { now = "unknown"; }
			text.Append( $"{queue.Type} queue: submitted {queue.Submitted}, flushed {Volatile.Read( ref queue.Flushed )}, completed {seen[queue.Type]} when last read, {now} read now; " );
			if ( computeQueue == graphicsQueue ) break;
		}

		lock ( recentSubmissions )
		{
			// The submissions around the first the GPU hadn't finished (where a hang or fault usually is), any the GPU got part
			// way through (the list it stopped in, when finished lists not yet read as done come before it), then the latest
			var now = Stopwatch.GetTimestamp();
			var skipped = false;
			for ( int i = 0; i < recentSubmissions.Length; i++ )
			{
				var (queue, value, name, held, ticks, markers) = recentSubmissions[(recentNext + i) % recentSubmissions.Length];
				if ( name is null && value == 0 ) continue;
				var completed = seen.GetValueOrDefault( queue );
				// An event's (held -2) last field is its detail, not a marker slot
				if ( i < recentSubmissions.Length - RecentSubmissionsShown && (value + 4 <= completed || value > completed + 16) && (held == -2 || !MarkersPartway( markers )) )
				{
					if ( !skipped ) text.Append( "\n  ..." );
					skipped = true;
					continue;
				}

				skipped = false;
				if ( held == -2 )
				{
					text.Append( $"\n  {name} {markers}, after {queue} {value} ({Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds:F0} ms ago)" );
					continue;
				}

				var done = seen.GetValueOrDefault( queue ) >= value ? "done" : "not seen done";
				text.Append( $"\n  {queue} {value} {name} ({(held < 0 ? "held" : $"with {held} held")}, {Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds:F0} ms ago) {done}{DescribeMarkers( markers )}" );
			}
		}

		text.Append( '\n' ).Append( DescribeBreadcrumbs() );
		return text.ToString();
	}

	/// <summary>The driver's VK_EXT_device_fault report after the device is lost: its description and the faulting addresses.</summary>
	void DescribeFault( System.Text.StringBuilder text )
	{
		if ( !faultReports || Vk.vkGetDeviceFaultInfoEXT == null )
		{
			text.Append( "no device fault report; " );
			return;
		}

		if ( ReadFault() is not { } fault )
		{
			text.Append( "no device fault report (the driver hasn't said the device is lost); " );
			return;
		}

		if ( fault.Problem is not null )
		{
			text.Append( $"{fault.Problem}; " );
			return;
		}

		ReadOnlySpan<string> kinds = ["none", "read invalid", "write invalid", "execute invalid", "ip unknown frame", "ip invalid frame", "ip fault frame"];
		text.Append( $"device fault: \"{fault.Description}\", {fault.Addresses.Length} addresses, {fault.Vendors.Length} vendor records" );
		foreach ( var (type, address, precisionReported) in fault.Addresses )
		{
			var kind = type >= 0 && type < kinds.Length ? kinds[type] : type.ToString();
			text.Append( $"\n  fault address {kind} 0x{address:X} (precision 0x{precisionReported:X})" );

			// The address is anywhere in its precision's power-of-two block
			var precision = Math.Max( precisionReported, 1UL );
			text.Append( $": {DescribeAddress( address & ~(precision - 1), precision )}" );
		}

		foreach ( var (description, code, data) in fault.Vendors ) text.Append( $"\n  vendor \"{description}\" code 0x{code:X} data 0x{data:X}" );
		text.Append( "\n" );
	}

	/// <summary>Submissions made to the GPU (<c>vkQueueSubmit2</c> calls) so far, on every queue. For profiling and tests.</summary>
	public long Submissions => Interlocked.Read( ref submissions );

	long submissions;

	/// <summary>Wait on the CPU until the GPU reaches <paramref name="point"/>.</summary>
	public void Wait( SyncPoint point ) => WaitFor( point, QueueWaitReason.Caller );

	// As Wait, counted as reason (QueueWaitTicksFor)
	internal void WaitFor( SyncPoint point, QueueWaitReason reason )
	{
		var queue = PointQueue( point );
		if ( point.Value > Volatile.Read( ref queue.Flushed ) ) Flush( queue );
		if ( point.Value > Volatile.Read( ref queue.Flushed ) ) throw UnknownPoint( point );
		Waited( reason, queue.Wait( point.Value ) );
	}

	/// <summary>Whether the GPU has reached <paramref name="point"/>.</summary>
	public bool IsComplete( SyncPoint point ) => PointQueue( point ).HasReached( point.Value );

	/// <summary>
	/// Whether the GPU has finished frame <paramref name="frameNumber"/> (a <see cref="FrameNumber"/>): it has closed, and each
	/// queue has reached where it had got when it closed. Never waits. For reading what a frame's lists copied to the CPU.
	/// </summary>
	public bool IsFrameComplete( ulong frameNumber )
	{
		lock ( frameSwitch )
		{
			var now = FrameNumber;
			if ( frameNumber >= now ) return false;
			if ( IsHung ) return false;

			// Its slot keeps where the queues had got until the frame that uses it next closes; one before that began only
			// once the GPU had finished it
			if ( now - frameNumber > (ulong)FramesInFlight ) return true;
			var closed = frames[(int)(frameNumber % (ulong)FramesInFlight)];
			return graphicsQueue.HasReached( closed.Graphics ) && computeQueue.HasReached( closed.Compute );
		}
	}

	/// <summary>The last point sent to the GPU on a queue: lists waiting to go with the next submission aren't in it.</summary>
	public SyncPoint LastFlushed( QueueType queue ) => new( queue, Volatile.Read( ref QueueFor( queue ).Flushed ) ) { Owner = this };

	/// <summary>
	/// Wait on the CPU until the GPU reaches <paramref name="point"/>, which must have been sent to it (<see cref="LastFlushed"/>),
	/// or until <paramref name="timeout"/> passes: true once it has (or the device is lost), false on the timeout. Unlike
	/// <see cref="Wait(SyncPoint)"/> it never takes the device as lost: for watching the GPU, not for work that needs it.
	/// </summary>
	public bool TryWait( SyncPoint point, TimeSpan timeout )
	{
		var queue = PointQueue( point );
		if ( IsLost || queue.HasReached( point.Value ) ) return true;
		if ( point.Value > Volatile.Read( ref queue.Flushed ) ) throw new InvalidOperationException( $"{queue.Type} {point.Value} hasn't been sent to the GPU" );

		var semaphore = queue.Timeline;
		var value = point.Value;
		var info = new VkSemaphoreWaitInfo { sType = VkStructureType.SemaphoreWaitInfo, semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
		return TryWaitDone( Vk.vkWaitSemaphores( Vk.Device, &info, (ulong)Math.Max( 0, timeout.Ticks ) * 100 ), queue.Type );
	}

	/// <summary>
	/// What <see cref="TryWait"/> makes of its wait's <paramref name="result"/>: false on the timeout, true once reached, and
	/// true once the device is lost, taken as lost then rather than thrown. Its watcher waits on a thread of its own, where a
	/// throw ended the process before the frame's own check of the loss could log what the GPU was doing and say so.
	/// </summary>
	internal bool TryWaitDone( VkResult result, QueueType queue = QueueType.Graphics )
	{
		if ( result == VkResult.Timeout ) return false;
		if ( result == VkResult.ErrorDeviceLost )
		{
			DriverSaysLost( result, "vkWaitSemaphores", queue );
			return true;
		}

		Check( result, "vkWaitSemaphores", queue );
		return true;
	}

	/// <summary>The last point submitted to a queue.</summary>
	public SyncPoint LastSubmitted( QueueType queue ) => new( queue, QueueFor( queue ).Submitted ) { Owner = this };

	DeviceQueue PointQueue( SyncPoint point )
	{
		if ( point.Owner is not null && point.Owner != this ) throw new ArgumentException( "This timeline point belongs to another device", nameof( point ) );
		if ( point.Queue is not (QueueType.Graphics or QueueType.Compute) ) throw new ArgumentOutOfRangeException( nameof( point ) );
		return QueueFor( point.Queue );
	}

	static InvalidOperationException UnknownPoint( SyncPoint point ) => new( $"{point.Queue} {point.Value} hasn't been submitted" );

	internal void Register( SwapChain swapChain )
	{
		lock ( swapChains ) swapChains.Add( swapChain );
	}

	/// <summary>Each swap chain's acquired images not waited for yet, and whether they were given back (<see cref="SwapChain.DescribeAcquires"/>).</summary>
	string DescribeAcquires()
	{
		SwapChain[] chains;
		lock ( swapChains ) chains = swapChains.ToArray();
		var text = "";
		foreach ( var chain in chains ) text += chain.DescribeAcquires();
		return text;
	}

	internal void Unregister( SwapChain swapChain )
	{
		lock ( swapChains ) swapChains.Remove( swapChain );
	}

	//
	// Copies outside any frame, which wait
	//

	// A thread's deferred uploads (DeferUploads): its writes on this device go into one list, not a submission each
	[ThreadStatic] static Device deferringDevice;
	[ThreadStatic] static CommandList deferredList;

	/// <summary>
	/// Until the scope is disposed, this thread's <see cref="WriteBuffer"/> and <see cref="WriteTexture"/> on this device are
	/// recorded into one list rather than each submitted and waited for. Disposing it ends the list with a barrier that makes
	/// the writes visible to everything after it and sends it with the next submission (<see cref="SubmitLater"/>), so work
	/// submitted after it reads them. For loading many resources in a frame without stalling on each. A scope inside
	/// another on the same thread shares the outer one.
	/// </summary>
	public UploadScope DeferUploads()
	{
		if ( deferringDevice is not null ) return default;
		deferringDevice = this;
		return new UploadScope( this );
	}

	/// <summary>See <see cref="DeferUploads"/>.</summary>
	public readonly struct UploadScope : IDisposable
	{
		readonly Device device;

		internal UploadScope( Device device ) => this.device = device;

		/// <summary>Send what the scope recorded with the next submission.</summary>
		public void Dispose()
		{
			if ( device is null ) return;
			var list = deferredList;
			deferringDevice = null;
			deferredList = null;
			if ( list is null ) return;

			try
			{
				list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
			}
			catch
			{
				list.Discard();
				throw;
			}
			device.SubmitLater( list );
		}
	}

	// The list this thread's writes go into while it defers them, or null
	CommandList DeferredUploads()
	{
		if ( deferringDevice != this ) return null;
		if ( deferredList is not null ) return deferredList;

		var list = BeginCommandList( QueueType.Graphics, "Deferred uploads" );
		lock ( frameSwitch ) list.ConfinedUploads = true;
		list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		return deferredList = list;
	}

	/// <summary>Whether uploads on this device are deferred on the current thread.</summary>
	public bool HasDeferredUploads => deferringDevice == this;

	/// <summary>
	/// Record work on one texture in this thread's deferred uploads, or return an invalid recorder outside the scope.
	/// The texture and any source buffer are retained until the recorded commands retire.
	/// </summary>
	public TextureTransfer DeferredTextureTransfer( TextureHandle texture, BufferHandle source = default )
	{
		var list = DeferredUploads();
		if ( list is null ) return default;
		lock ( frameSwitch )
		{
			if ( list.ConfinedUploads )
			{
				var pins = list.UploadPins ??= new();
				pins.Add( (Get( texture ).Image, true) );
				if ( source.IsValid ) pins.Add( (Get( source ).Buffer, false) );
			}
		}
		return new( list, texture, source );
	}

	/// <summary>A transfer-only recorder bound to one texture, for uploads with explicit resource lifetimes.</summary>
	public readonly ref struct TextureTransfer
	{
		readonly CommandList list;
		readonly TextureHandle texture;
		readonly BufferHandle pinnedSource;

		/// <summary>Record transfers on the bound texture in an existing command list.</summary>
		public TextureTransfer( CommandList list, TextureHandle texture ) : this( list, texture, default ) { }

		internal TextureTransfer( CommandList list, TextureHandle texture, BufferHandle pinnedSource )
		{
			this.list = list;
			this.texture = texture;
			this.pinnedSource = pinnedSource;
		}

		/// <summary>Whether a deferred upload scope was active.</summary>
		public bool IsValid => list is not null;

		/// <summary>Transition the bound texture. The recorder supplies the texture handle.</summary>
		public void Barrier( TextureBarrier barrier )
		{
			barrier.Texture = texture;
			list.Barrier( barrier );
		}

		/// <summary>
		/// Initialize a new sampled color texture, leaving it shader-readable. Each mip holds tightly packed texels
		/// for all layers or depth slices. Optional offsets locate those bytes within their arrays. Invalid data or
		/// failure to stage the upload does not record any commands.
		/// </summary>
		public void Initialize( ReadOnlySpan<byte[]> mips, ReadOnlySpan<int> offsets = default )
			=> list.InitializeTexture( texture, mips, offsets );

		/// <summary>Upload tightly packed texels to the bound texture.</summary>
		public void Update( ReadOnlySpan<byte> data, int mip, int layer, int width, int height, int x = 0, int y = 0 )
			=> list.UpdateTexture( texture, data, mip, layer, width, height, x, y );

		/// <summary>Upload tightly packed texels at a depth slice of the bound volume texture.</summary>
		public void UpdateVolumeBand( ReadOnlySpan<byte> data, int mip, int width, int height, int y, int z )
			=> list.UpdateTexture( texture, data, mip, 0, width, height, 0, y, z, 1 );

		/// <summary>Copy raw texels from a buffer to the bound texture.</summary>
		public void CopyFrom( BufferHandle source, long offset, int mip, int layer, int width, int height, int x = 0, int y = 0 )
		{
			if ( list.ConfinedUploads && source != pinnedSource )
			{
				var device = list.Owner;
				lock ( device.frameSwitch ) (list.UploadPins ??= new()).Add( (device.Get( source ).Buffer, false) );
			}
			list.CopyBufferToTexture( source, offset, texture, mip, layer, width, height, x, y );
		}

		/// <summary>Blit between two mips of the same layer of the bound texture.</summary>
		public void Blit( (int X, int Y, int Width, int Height) from, (int X, int Y, int Width, int Height) to, Filter filter, int sourceMip, int destinationMip, int layer )
			=> list.Blit( texture, from, texture, to, filter, sourceMip, destinationMip, layer, layer );

		/// <summary>Fill the bound texture with a color.</summary>
		public void Clear( System.Numerics.Vector4 color ) => list.ClearTexture( texture, color );
	}

	/// <summary>
	/// The list this thread's writes go into in a <see cref="DeferUploads"/> scope (begun on first use), or null outside one:
	/// for other loading work (a new texture's clear) to go with them rather than in a submission of its own. Transfers only:
	/// the scope ends it with a barrier from transfers to everything after.
	/// </summary>
	public CommandList DeferredList
	{
		get
		{
			var list = DeferredUploads();
			// Once the caller can add its own commands, resource usage is no longer known to these helpers.
			if ( list is { ConfinedUploads: true } )
			{
				lock ( frameSwitch ) list.ConfinedUploads = false;
			}
			return list;
		}
	}

	long deferredBytes;

	/// <summary>Bytes written in <see cref="DeferUploads"/> scopes so far, for capping how much a frame uploads.</summary>
	public long DeferredUploadBytes => Interlocked.Read( ref deferredBytes );

	/// <summary>
	/// Copy <paramref name="data"/> into a buffer at <paramref name="offset"/> now, and wait for it (or, in a
	/// <see cref="DeferUploads"/> scope, with the scope's list). For loading; per-frame data goes through
	/// <see cref="CommandList.UpdateBuffer"/>. The caller must synchronize uses of the destination range on other queues.
	/// Mapped buffers are written directly by the CPU; the caller must ensure no in-flight work on any queue uses that range.
	/// </summary>
	public void WriteBuffer( BufferHandle buffer, ReadOnlySpan<byte> data, long offset = 0 )
	{
		var gated = EnterGate();
		try
		{
			ref var record = ref Get( buffer );
			ArgumentOutOfRangeException.ThrowIfNegative( offset );
			ArgumentOutOfRangeException.ThrowIfGreaterThan( offset, record.Size );
			ArgumentOutOfRangeException.ThrowIfGreaterThan( (long)data.Length, record.Size - offset, nameof( data ) );

			if ( record.Memory.Mapped != 0 )
			{
				data.CopyTo( new Span<byte>( (void*)(record.Memory.Mapped + (nint)offset), data.Length ) );
				return;
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}

		if ( DeferredUploads() is { } deferred )
		{
			lock ( frameSwitch )
			{
				if ( deferred.ConfinedUploads )
					(deferred.UploadPins ??= new()).Add( (Get( buffer ).Buffer, false) );
			}
			deferred.UpdateBuffer( buffer, data, offset );
			Interlocked.Add( ref deferredBytes, data.Length );
			return;
		}

		var list = BeginCommandList( QueueType.Graphics, "WriteBuffer" );
		try
		{
			list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
			list.UpdateBuffer( buffer, data, offset );

			// Waiting for the copy doesn't make it visible to the GPU's later reads: this does, as a deferred scope's end does
			list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
		}
		catch
		{
			list.Discard();
			throw;
		}
		SubmitAndRecycle( list );
	}

	/// <summary>
	/// Submit a list, wait for it, and recycle it at once rather than with its frame: a load that writes many textures
	/// before the first frame would otherwise keep every write's upload memory until then. Whether the GPU is seen to have
	/// finished it: false once the device is lost while waiting, when it may still be running.
	/// </summary>
	bool SubmitAndRecycle( CommandList list, QueueWaitReason reason = QueueWaitReason.Upload )
	{
		var point = Submit( list );
		WaitFor( point, reason );
		var done = SeenToFinish( point );
		TryRecycle( list, point );
		return done;
	}

	/// <summary>
	/// Recycle a list submitted at <paramref name="submitted"/> (what <see cref="Submit"/> returned) now rather than with its
	/// frame, once the GPU has finished it. False when it hasn't, or the list began before the current frame (its frame
	/// recycles it). For lists submitted while no frame begins: a window presenting its last output again through a long load
	/// took a list each time, each holding a command pool of its own until the next frame (about a thousand in one load).
	/// </summary>
	public bool TryRecycle( CommandList list, SyncPoint submitted )
	{
		if ( !submitted.IsValid || !IsComplete( submitted ) ) return false;

		// Under the frame switch, and only a list begun in the current frame: never one a switch going on is recycling
		lock ( frameSwitch )
		{
			lock ( frame.Lists )
			{
				if ( list.Submitted != submitted || list.Frame != FrameNumber || !frame.Lists.Remove( list ) ) return false;
			}
		}

		list.Recycle();
		freeLists[(int)list.Queue].Add( list );
		return true;
	}

	/// <summary>
	/// Copy <paramref name="data"/> into a buffer, with the same synchronization requirements as the byte overload.
	/// </summary>
	public void WriteBuffer<T>( BufferHandle buffer, ReadOnlySpan<T> data, long offset = 0 ) where T : unmanaged => WriteBuffer( buffer, MemoryMarshal.AsBytes( data ), offset );

	/// <summary>
	/// Fill one mip of one layer of a texture now, from tightly packed rows, and wait (or, in a <see cref="DeferUploads"/>
	/// scope, with the scope's list). It's left in
	/// <see cref="ImageLayout.ShaderRead"/>, after <paramref name="from"/> (Undefined for a new texture, which is also what
	/// discards the rest of its contents).
	/// </summary>
	public void WriteTexture( TextureHandle texture, ReadOnlySpan<byte> data, int mip = 0, int layer = 0, ImageLayout from = ImageLayout.Undefined )
	{
		var info = InfoOf( texture );
		WriteTextureRows( texture, data, mip, layer, 0, Math.Max( info.Height >> mip, 1 ), from );
	}

	/// <summary>
	/// As <see cref="WriteTexture"/>, only the band of a 2D mip's <paramref name="height"/> texel rows from <paramref name="y"/>
	/// (a multiple of the format's block height): a mip written a band at a time, each band after the first from
	/// <see cref="ImageLayout.ShaderRead"/> so the bands before it stay.
	/// </summary>
	public void WriteTextureRows( TextureHandle texture, ReadOnlySpan<byte> data, int mip, int layer, int y, int height, ImageLayout from )
	{
		var deferred = DeferredUploads();
		var list = deferred ?? BeginCommandList( QueueType.Graphics, "WriteTexture" );
		try
		{
			if ( deferred is { ConfinedUploads: true } )
			{
				lock ( frameSwitch ) (deferred.UploadPins ??= new()).Add( (Get( texture ).Image, true) );
			}
			var info = InfoOf( texture );
			list.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = from,
				NewLayout = ImageLayout.CopyDestination,
				SourceStage = PipelineStage.AllCommands,
				SourceAccess = MemoryAccess.MemoryWrite,
				DestinationStage = PipelineStage.Transfer,
				DestinationAccess = MemoryAccess.TransferWrite,
				BaseMip = mip,
				MipCount = 1,
				BaseLayer = layer,
				LayerCount = 1,
			} );

			list.UpdateTexture( texture, data, mip, layer, Math.Max( info.Width >> mip, 1 ), height, 0, y );
			list.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = ImageLayout.CopyDestination,
				NewLayout = ImageLayout.ShaderRead,
				SourceStage = PipelineStage.Transfer,
				SourceAccess = MemoryAccess.TransferWrite,
				DestinationStage = PipelineStage.AllCommands,
				DestinationAccess = MemoryAccess.MemoryRead,
				BaseMip = mip,
				MipCount = 1,
				BaseLayer = layer,
				LayerCount = 1,
			} );
		}
		catch
		{
			if ( deferred is null ) list.Discard();
			throw;
		}

		if ( deferred is null ) SubmitAndRecycle( list );
		else Interlocked.Add( ref deferredBytes, data.Length );
	}

	/// <summary>
	/// Point the bindless table's vertex cache (binding 49) or pipeline texture indices (binding 60) at a storage buffer.
	/// Only while no submitted work reads them.
	/// </summary>
	public void SetBindlessBuffer( int binding, BufferHandle buffer )
	{
		if ( binding != ShaderAbi.BindlessVertexCache && binding != ShaderAbi.BindlessPipelineTextures ) throw new ArgumentException( $"Binding {binding} isn't a bindless buffer" );
		ref var record = ref Get( buffer );
		Bindless.SetBuffer( binding, record.Buffer, (ulong)record.Size );
		if ( binding == ShaderAbi.BindlessVertexCache ) vertexCacheBuffer = buffer;
		else pipelineTexturesBuffer = buffer;
	}

	/// <summary>Restore a fixed binding to this device's default, if it still names the releasing owner's buffer. The GPU must be idle.</summary>
	public void ResetBindlessBuffer( int binding, BufferHandle releasing )
	{
		if ( binding != ShaderAbi.BindlessVertexCache && binding != ShaderAbi.BindlessPipelineTextures ) throw new ArgumentException( $"Binding {binding} isn't a bindless buffer" );
		ref var current = ref (binding == ShaderAbi.BindlessVertexCache ? ref vertexCacheBuffer : ref pipelineTexturesBuffer);
		if ( !releasing.IsValid || current != releasing ) return;
		Bindless.ResetBuffer( binding );
		current = default;
	}

	/// <summary>
	/// A storage buffer's slot in the bindless raw buffer array (<c>g_bindless_VertexBuffers</c>, binding 63), added the
	/// first time it's asked for and freed with the buffer. Ask before recording work that reads it, at any time: the slot
	/// is written while no recorded or submitted work reads it, which every device Borealis.Gpu admits allows.
	/// </summary>
	public int BindlessIndex( BufferHandle buffer ) => TryBindlessIndex( buffer, out var slot ) ? slot : throw new GpuException( $"The bindless table is out of raw buffer slots ({BindlessTable.BufferCount})" );

	/// <summary>
	/// Bumped as a raw buffer slot is written on a device without update-after-bind for storage buffers: a list binds the
	/// bindless set again before its next draw or dispatch once it moves (<see cref="CommandList"/>).
	/// </summary>
	internal int BindlessEpoch;

	/// <summary>How many slots the bindless raw buffer array has.</summary>
	public int RawBufferSlots => BindlessTable.BufferCount;

	/// <summary>
	/// As <see cref="BindlessIndex(BufferHandle)"/>, or false when no more than <paramref name="reserve"/> slots of the raw
	/// buffer array are left: for buffers that can be read another way without one, leaving the rest to those that can't.
	/// </summary>
	public bool TryBindlessIndex( BufferHandle buffer, out int slot, int reserve = 0 )
	{
		ref var record = ref Get( buffer );

		// Acquire: a slot seen here was published after its descriptor was written and the epoch moved (below)
		slot = Volatile.Read( ref record.BindlessSlot ) - 1;
		if ( slot >= 0 ) return true;
		if ( (record.Usage & BufferUsage.Storage) == 0 ) throw new ArgumentException( $"{record.Name} isn't a storage buffer" );

		var gated = EnterGate();
		try
		{
			lock ( Bindless )
			{
				slot = record.BindlessSlot - 1;
				if ( slot >= 0 ) return true;
				if ( !Bindless.TryAddBuffer( record.Buffer, 0, (ulong)record.Size, out slot, reserve ) ) return false;

				// Without update-after-bind a bound table's descriptors may be read as it's bound: lists bind it again
				// before their next draw or dispatch, so what they record next sees the new slot. The epoch moves after the
				// descriptor's written and before the slot's published (a release write), so no thread can hold the slot
				// while its list's binding still predates it
				if ( !Bindless.BuffersUpdateAfterBind ) Interlocked.Increment( ref BindlessEpoch );
				Volatile.Write( ref record.BindlessSlot, slot + 1 );
				return true;
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	void DestroyFrames()
	{
		if ( frames is null ) return;
		FinishResets();

		foreach ( var f in frames )
		{
			foreach ( var list in f.Lists ) list.Destroy();
			f.Lists.Clear();
		}

		foreach ( var bag in freeLists )
		{
			while ( bag.TryTake( out var list ) ) list.Destroy();
		}

		while ( listsToFree.TryDequeue( out var spare ) ) spare.Destroy();

		foreach ( var pages in FreePages )
		{
			while ( pages.TryTake( out var page ) ) DestroyPage( page );
		}

		lock ( freeBigPages )
		{
			foreach ( var page in freeBigPages ) DestroyPage( page );
			freeBigPages.Clear();
			freeBigPageBytes = 0;
		}

		// Pools being made ahead first
		while ( Volatile.Read( ref makingDescriptorPools ) != 0 ) Thread.Sleep( 1 );
		while ( TryTakeDescriptorPool( out var pool ) ) Vk.vkDestroyDescriptorPool( Vk.Device, pool, null );
	}
}

/// <summary>Spare pages of one size; maintenance claims only pages selected for destruction.</summary>
internal sealed class UploadPagePool
{
	readonly List<UploadPage> pages = new();

	public int Count { get { lock ( pages ) return pages.Count; } }
	public void Add( UploadPage page ) { lock ( pages ) pages.Add( page ); }
	public void Snapshot( List<UploadPage> destination ) { lock ( pages ) destination.AddRange( pages ); }

	public bool TryPeek( out UploadPage page )
	{
		lock ( pages )
		{
			page = pages.Count > 0 ? pages[^1] : null;
			return page is not null;
		}
	}

	public bool TryTake( out UploadPage page )
	{
		lock ( pages )
		{
			if ( pages.Count == 0 )
			{
				page = null;
				return false;
			}
			var last = pages.Count - 1;
			page = pages[last];
			pages.RemoveAt( last );
			return true;
		}
	}

	public void TakeExcess( int excess, int spare, List<UploadPage> destination )
	{
		lock ( pages )
		{
			var count = Math.Min( excess, pages.Count - spare );
			if ( count <= 0 ) return;
			pages.Sort( static ( a, b ) => a.Block.Used.CompareTo( b.Block.Used ) );
			for ( int i = 0; i < count; i++ ) destination.Add( pages[i] );
			pages.RemoveRange( 0, count );
		}
	}

	public void TakeBlock( Memory.MemoryBlock block, List<UploadPage> destination )
	{
		lock ( pages )
		{
			var kept = 0;
			foreach ( var page in CollectionsMarshal.AsSpan( pages ) )
			{
				if ( page.Block == block ) destination.Add( page );
				else pages[kept++] = page;
			}
			pages.RemoveRange( kept, pages.Count - kept );
		}
	}
}


/// <summary>
/// A chunk of always-mapped upload memory a command list sub-allocates per-frame data from.
/// </summary>
internal sealed class UploadPage
{
	public BufferHandle Buffer;
	public Memory.MemoryBlock Block;
	public ulong VkBuffer;
	public nint Mapped;
	public long Size;
	public long Used;

	/// <summary>Its size's index in <see cref="CommandList.PageSizes"/>, or -1 for a page made for one big request.</summary>
	public int Class;

	/// <summary>For a big one kept free (<see cref="Device.ReturnBigPage"/>): the frame it was given back in.</summary>
	public ulong FreeFrame;
}
