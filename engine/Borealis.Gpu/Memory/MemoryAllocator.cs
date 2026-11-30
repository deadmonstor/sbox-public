using Borealis.Gpu.Vulkan;

namespace Borealis.Gpu.Memory;

/// <summary>
/// Part of a <see cref="MemoryBlock"/> a buffer or image is bound to.
/// </summary>
internal readonly record struct Allocation( MemoryBlock Block, ulong Offset, ulong Size, int Node )
{
	public ulong Memory => Block.Memory;

	/// <summary>Where it's mapped on the CPU, or 0 for device-only memory.</summary>
	public nint Mapped => Block.Mapped == 0 ? 0 : Block.Mapped + (nint)Offset;
}

/// <summary>
/// Suballocates device memory: blocks per memory type, separately for buffers and images so
/// <c>bufferImageGranularity</c> never matters, large blocks for big allocations (<see cref="LargeBlockSize"/>), dedicated
/// allocations for the biggest, and a spare block of a kind made ahead on a worker once the last is taken. An allocation goes into the
/// fullest block it fits in, so lightly used blocks drain and go back to the driver once empty: at once while another
/// empty block of their kind is kept, the last one after <see cref="SpareFrames"/> frames (<see cref="Trim"/>). The driver's
/// free of a block (0.3 ms, up to 7 ms for a big one) is made on a worker: a map's unload freed 85 blocks in one frame.
/// </summary>
internal sealed unsafe class MemoryAllocator : IDisposable
{
	readonly VkDeviceApi vk;
	readonly VkPhysicalDeviceMemoryProperties properties;
	readonly bool integrated;
	readonly ulong blockSize;
	readonly uint ordinaryTypes, systemTypes;
	readonly List<MemoryBlock> blocks = new();

	// Shared blocks by kind, so a lookup goes over its own kind's only: going over every block, each a cache miss, took
	// most of an allocation's time once a map had a few hundred
	readonly Dictionary<(int Type, bool Images, bool Large, bool Content, bool Fallback), Kind> kinds = new();

	sealed class Kind
	{
		public readonly MemoryBlock[] Fits = new MemoryBlock[64];
		public ulong FitMask;
		public int PackStart;
		public MemoryBlock MovesInto;
		public ulong DrainGeneration;

		public readonly List<MemoryBlock> Blocks = new();

		/// <summary>Its empty blocks, each a spare.</summary>
		public int Spares;

		/// <summary>The block being emptied, or null.</summary>
		public MemoryBlock Draining;

		/// <summary>Whether moves out of it may make one block (of <see cref="DrainMakes"/>), and whether they have.</summary>
		public bool DrainMayMake, DrainMade;

		/// <summary>Whether that block is being made on a worker (<see cref="MakeDrainBlocksAhead"/>).</summary>
		public bool DrainMaking;

		/// <summary>The size of the one block moves out of the block being drained may make: <see cref="DrainBlockSize"/> or twice it.</summary>
		public ulong DrainMakes;

		/// <summary>The frame a shared block of this kind was last made in.</summary>
		public ulong LastNewBlock;

		/// <summary>When (<see cref="System.Diagnostics.Stopwatch"/> ticks) a shared block of this kind was last made.</summary>
		public long LastNewBlockTicks;

		/// <summary>
		/// For images that aren't content: the size, at its alignment, of the last allocation to take an empty block of the
		/// kind, so the next block holds a whole number of them (<see cref="WholeUnits"/>); 0 for none.
		/// </summary>
		public ulong Unit;
	}

	// Empty blocks kept as spares (shared ones, and big buffers' own allocations), which Trim frees after a while
	readonly List<MemoryBlock> spares = new();
	readonly List<MemoryBlock>[] heapSpares;
	readonly SortedList<ulong, List<MemoryBlock>>[] imageSpares;
	readonly Dictionary<(int Type, ulong Size, bool Fallback), List<MemoryBlock>> pageSpares = new();
	readonly Stack<List<MemoryBlock>> spareLists = new();
	readonly object allocationLock = new();
	ulong frame;

	/// <summary>The device, for profiler zones around driver allocations; null for none.</summary>
	internal Device Owner { get; init; }
	internal uint MaxMemoryAllocations { get; init; } = uint.MaxValue;

	/// <summary>Frames an empty block is kept for in case its kind is needed again, before it's freed.</summary>
	public const ulong SpareFrames = 300;

	/// <summary>
	/// Seconds an empty block, a free upload page or a spare command list is kept as well as <see cref="SpareFrames"/> frames:
	/// at a menu's thousands of frames a second, 300 frames are a fraction of a second, and blocks were freed and made again a
	/// few times a second. 0 (a standalone allocator's) goes by frames only; a device's takes <see cref="DeviceSpareSeconds"/>.
	/// </summary>
	public double SpareSeconds { get; set; }

	/// <summary><see cref="SpareSeconds"/> for a device's allocator: 5, or <c>BOREALIS_SPARE_SECONDS</c> (0 goes by frames only).</summary>
	public static double DeviceSpareSeconds { get; set; } = double.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_SPARE_SECONDS" ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds ) ? seconds : 5;

	/// <summary>Whether <paramref name="since"/> (<see cref="System.Diagnostics.Stopwatch"/> ticks) is <see cref="SpareSeconds"/> ago.</summary>
	internal bool KeptLongEnough( long since ) => SpareSeconds <= 0 || System.Diagnostics.Stopwatch.GetElapsedTime( since ).TotalSeconds >= SpareSeconds;

	/// <summary>Size of the shared blocks; allocations over a quarter of it get their own.</summary>
	public ulong BlockSize => blockSize;

	/// <summary>The device's memory types and heaps.</summary>
	public VkPhysicalDeviceMemoryProperties MemoryProperties => properties;

	/// <summary>Bytes allocated from the driver.</summary>
	public ulong Reserved { get; private set; }

	/// <summary>Bytes handed out.</summary>
	public ulong Used { get; private set; }

	/// <summary>Allocations made so far, for telling whether any happen per frame.</summary>
	public long Allocations { get; private set; }

	public MemoryAllocator( VkDeviceApi vk, in VkPhysicalDeviceMemoryProperties properties, bool integrated )
	{
		this.vk = vk;
		for ( int i = 0; i < properties.memoryTypeCount; i++ )
		{
			var flags = properties.Type( i ).propertyFlags;
			// This allocator never binds transient-only or protected memory.
			const uint protectedMemory = 0x20;
			if ( (flags & (Vk.MemoryLazilyAllocated | protectedMemory)) != 0 ) continue;
			ordinaryTypes |= 1u << i;
			if ( (flags & Vk.MemoryDeviceLocal) == 0 ) systemTypes |= 1u << i;
		}
		this.properties = properties;
		this.integrated = integrated;

		var heapCount = (int)properties.memoryHeapCount;
		heapReserved = new long[heapCount];
		heapUsed = new long[heapCount];
		driverUsage = new long[heapCount];
		driverBudget = new long[heapCount];
		reservedAtFetch = new long[heapCount];
		heapPeak = new long[heapCount];
		heapFreeing = new long[heapCount];
		heapNative = new long[heapCount];
		heapAllocating = new long[heapCount];
		heapSpares = new List<MemoryBlock>[heapCount];
		imageSpares = new SortedList<ulong, List<MemoryBlock>>[properties.memoryTypeCount];
		for ( int i = 0; i < heapCount; i++ ) driverBudget[i] = (long)(properties.Heap( i ).size / 10 * 8);

		// Small blocks: a part-used block holds back at most this much, and one emptied by a level or play mode goes back
		// to the driver
		blockSize = 16ul << 20;
	}

	/// <summary>
	/// The most a device-local heap the host sees through holds and is still the small window onto video memory (without
	/// resizable BAR), which uploads keep out of.
	/// </summary>
	public const ulong SmallWindowBytes = 256ul << 20;

	/// <summary>
	/// Choose the memory type for <paramref name="location"/> among <paramref name="typeBits"/>.
	/// </summary>
	public int FindType( uint typeBits, MemoryLocation location )
	{
		var type = FindTypeOrNone( typeBits, location );
		if ( type < 0 ) throw new GpuException( $"No memory type suits {location} memory (type bits {typeBits:X})" );
		return type;
	}

	int FindTypeOrNone( uint typeBits, MemoryLocation location )
	{
		typeBits &= ordinaryTypes;
		var best = -1;
		var bestScore = int.MinValue;

		for ( int i = 0; i < properties.memoryTypeCount; i++ )
		{
			if ( (typeBits & (1u << i)) == 0 ) continue;

			var flags = properties.Type( i ).propertyFlags;
			var deviceLocal = (flags & Vk.MemoryDeviceLocal) != 0;
			var hostVisible = (flags & Vk.MemoryHostVisible) != 0;
			var coherent = (flags & Vk.MemoryHostCoherent) != 0;
			var cached = (flags & Vk.MemoryHostCached) != 0;

			int score;
			switch ( location )
			{
				case MemoryLocation.Device:
					score = (deviceLocal ? 100 : 0) - (hostVisible ? 10 : 0);
					break;

				case MemoryLocation.Upload:
					if ( !hostVisible || !coherent ) continue;
					// Write-combined system memory on discrete GPUs keeps the small device-local window free. An integrated
					// GPU's device-local memory is system memory, unless its driver shows it to the host only through such a
					// window too (a Ryzen's, 256 MiB): uploads filled that and ran out
					var window = deviceLocal && properties.Heap( (int)properties.Type( i ).heapIndex ).size <= SmallWindowBytes;
					score = integrated && !window ? (deviceLocal ? 100 : 50) : (deviceLocal ? 10 : 100);
					score -= cached ? 5 : 0;
					break;

				default:
					if ( !hostVisible || !coherent ) continue;
					score = (cached ? 100 : 10) - (deviceLocal && !integrated ? 5 : 0);
					break;
			}

			if ( score > bestScore )
			{
				bestScore = score;
				best = i;
			}
		}

		return best;
	}

	/// <summary>
	/// Bytes of device allocations in system memory because video memory ran out (<c>VK_ERROR_OUT_OF_DEVICE_MEMORY</c>) or
	/// was over its budget: slower to read on the GPU, but the load goes on rather than failing. They're kept in blocks of
	/// their own, which drain as what's in them is freed.
	/// </summary>
	public long SystemFallbackBytes { get; private set; }

	// Per heap: bytes of blocks and bytes handed out; the driver's usage and budget when last read, and our reserved then
	readonly long[] heapReserved, heapUsed, driverUsage, driverBudget, reservedAtFetch, heapPeak, heapFreeing;
	readonly long[] heapNative, heapAllocating;
	uint allocationCount;
	long memoryChanges;
	int changingMemory;

	// Only correlate a native measurement to a local baseline if no vkAllocateMemory or vkFreeMemory spans it.
	public long BeginBudgetSample()
	{
		lock ( allocationLock ) return changingMemory == 0 ? memoryChanges : -1;
	}

	/// <summary>
	/// An artificial budget in bytes for each device-local heap, or 0 for the driver's alone: device-local allocations that
	/// would take the heap's usage past it fail as the driver's would when video memory is full, so out-of-memory handling
	/// can be tried on any machine (<see cref="DeviceOptions.MemoryBudgetBytes"/>).
	/// </summary>
	public long BudgetLimit { get; set; }

	/// <summary>Whether a device allocation that doesn't fit video memory goes to system memory (on), or fails. Off for tests.</summary>
	public bool SystemFallback { get; set; } = true;

	/// <summary>Buffers' blocks are made with device addresses (<see cref="DeviceOptions.BufferAddresses"/>).</summary>
	public bool DeviceAddresses { get; init; }

	/// <summary>For tests: device allocations fail as if video memory were full (going to system memory with <see cref="SystemFallback"/>).</summary>
	internal bool RefuseDeviceLocal { get; set; }

	/// <summary>
	/// Take the driver's usage and budget per heap (VK_EXT_memory_budget), indexed by heap; between calls, usage is estimated
	/// from what this allocator reserves and frees.
	/// </summary>
	public void UpdateBudget( ReadOnlySpan<ulong> usage, ReadOnlySpan<ulong> budget, long sample = long.MaxValue )
	{
		lock ( allocationLock )
		{
			var stable = sample == long.MaxValue || changingMemory == 0 && sample == memoryChanges;
			for ( int i = 0; i < heapReserved.Length && i < usage.Length && i < budget.Length; i++ )
			{
				if ( stable )
				{
					driverUsage[i] = (long)usage[i];
					reservedAtFetch[i] = heapNative[i];
				}
				driverBudget[i] = (long)Math.Min( budget[i], properties.Heap( i ).size );

				// A sample above the peak is the peak, even if the next is lower and no block is made between
				LatchPeak( i );
			}

			if ( overBudget && !AnyOverBudget() ) overBudget = false;
		}
	}

	/// <summary>Without VK_EXT_memory_budget: usage is what this allocator reserved, the budget 80% of each heap.</summary>
	public void UpdateBudgetWithoutDriver()
	{
		lock ( allocationLock )
		{
			for ( int i = 0; i < heapReserved.Length; i++ )
			{
				driverUsage[i] = heapNative[i];
				reservedAtFetch[i] = heapNative[i];
			}

			if ( overBudget && !AnyOverBudget() ) overBudget = false;
		}
	}

	/// <summary>Each heap's budget and use, into <paramref name="heaps"/> as far as it reaches; the number of heaps. Allocates nothing.</summary>
	public int GetHeaps( Span<MemoryHeapBudget> heaps )
	{
		lock ( allocationLock )
		{
			for ( int i = 0; i < heapReserved.Length && i < heaps.Length; i++ )
			{
				heaps[i] = new MemoryHeapBudget
				{
					Index = i,
					DeviceLocal = DeviceLocalHeap( i ),
					Size = (long)properties.Heap( i ).size,
					Budget = HeapBudget( i ),
					Usage = HeapUsage( i ),
					Reserved = heapReserved[i],
					Used = heapUsed[i],
				};
			}

			return heapReserved.Length;
		}
	}

	/// <summary>
	/// The most a heap's usage (<see cref="GetHeaps"/>'s: the driver's figure as of its last sample, adjusted for what this
	/// allocator reserved since) has reached since <see cref="ResetPeaks"/>, latched as blocks are made, as each driver sample
	/// comes and when asked, with blocks queued for the driver's free counted until they're freed: a load's peak, which
	/// sampling at frames' starts misses when what it took was freed before the next.
	/// </summary>
	public long PeakUsage( int heap )
	{
		lock ( allocationLock )
		{
			if ( heap >= heapPeak.Length ) return 0;
			LatchPeak( heap );
			return heapPeak[heap];
		}
	}

	// Under the lock: the heap's usage now, with blocks queued for the driver's free that it hasn't freed yet, into its peak
	void LatchPeak( int heap ) => heapPeak[heap] = Math.Max( heapPeak[heap], NativeHeapUsage( heap ) );

	/// <summary>Start every heap's <see cref="PeakUsage"/> again from its usage now.</summary>
	public void ResetPeaks()
	{
		lock ( allocationLock )
		{
			for ( int i = 0; i < heapPeak.Length; i++ ) heapPeak[i] = NativeHeapUsage( i );
		}
	}

	/// <summary>Device allocations refused for going over a heap's budget so far (made in system memory instead, or failed).</summary>
	public long OverBudgetAllocations { get; private set; }

	/// <summary>Where the warning goes, said once each time video memory goes over its budget until it's back under.</summary>
	public Action<string> Warn { get; set; }

	bool overBudget;

	bool DeviceLocalHeap( int heap ) => (properties.Heap( heap ).flags & Vk.HeapDeviceLocal) != 0;

	// Under the lock
	long NativeHeapUsage( int heap ) => Math.Max( driverUsage[heap] + heapNative[heap] - reservedAtFetch[heap], heapNative[heap] );
	long HeapUsage( int heap ) => Math.Max( NativeHeapUsage( heap ) - heapFreeing[heap], 0 );

	long HeapBudget( int heap ) => BudgetLimit > 0 && DeviceLocalHeap( heap ) ? Math.Min( BudgetLimit, driverBudget[heap] ) : driverBudget[heap];

	bool AnyOverBudget()
	{
		for ( int i = 0; i < heapReserved.Length; i++ )
		{
			if ( DeviceLocalHeap( i ) && NativeHeapUsage( i ) + heapAllocating[i] > HeapBudget( i ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// Before asking the driver for <paramref name="size"/> bytes on <paramref name="heap"/>: fail as the driver would when
	/// video memory is full if it would take the heap past the artificial budget (<see cref="BudgetLimit"/>), or past the
	/// driver's for <paramref name="content"/>, which can live in system memory while streaming drops detail. Only when
	/// the allocation can go to system memory instead (<paramref name="refusable"/>); others (and other allocations past
	/// the driver's budget: targets, tables) are left for the driver to place.
	/// </summary>
	void ReserveNative( int heap, ulong size, bool content, bool refusable, bool ahead )
	{
		if ( size > properties.Heap( heap ).size ) throw new GpuException( "vkAllocateMemory (allocation is larger than its heap)", VkResult.ErrorOutOfDeviceMemory );
		for ( var retry = false; ; retry = true )
		{
			string warning = null;
			bool countLimit, reclaimed;
			lock ( allocationLock )
			{
				if ( disposed ) throw new GpuException( "vkAllocateMemory (allocator shutting down)", VkResult.ErrorOutOfDeviceMemory );
				countLimit = allocationCount >= MaxMemoryAllocations;
				var needed = (long)size - (HeapBudget( heap ) - NativeHeapUsage( heap ) - heapAllocating[heap]);
				var over = DeviceLocalHeap( heap ) && refusable && (content || BudgetLimit > 0) && needed > 0;
				if ( !countLimit && !over )
				{
					allocationCount++;
					changingMemory++;
					heapAllocating[heap] += (long)size;
					return;
				}

				var freeing = over ? heapFreeing[heap] : !releasing.IsEmpty || releasesRunning > 0 ? 1 : 0;
				reclaimed = !retry && !ahead && (over
					? needed <= freeing || FreeSparesLocked( heap, needed - freeing ) || freeing > 0
					: freeing > 0 || FreeSparesLocked( -1, 1 ));
				if ( !reclaimed && over && !ahead )
				{
					OverBudgetAllocations++;
					if ( !overBudget )
					{
						overBudget = true;
						warning = $"video memory is over its budget ({NativeHeapUsage( heap ) >> 20} MiB used, {HeapBudget( heap ) >> 20} MiB budget{(BudgetLimit > 0 ? ", capped" : "")}): textures and geometry go to system memory and streamed textures drop detail";
					}
				}
			}

			if ( reclaimed )
			{
				FinishReleases();
				continue;
			}
			if ( warning is not null ) Warn?.Invoke( warning );
			throw new GpuException( countLimit ? "vkAllocateMemory (device allocation count limit)" : "vkAllocateMemory (over the memory budget)", VkResult.ErrorOutOfDeviceMemory );
		}
	}

	void FinishAllocation( int heap, ulong size, bool success )
	{
		lock ( allocationLock )
		{
			heapAllocating[heap] -= (long)size;
			if ( success ) heapNative[heap] += (long)size;
			else allocationCount--;
			memoryChanges++;
			changingMemory--;
			if ( success ) LatchPeak( heap );
		}
	}

	/// <summary>Bytes handed out from a block of <paramref name="type"/> change by <paramref name="bytes"/>; under the lock.</summary>
	void CountUsed( int type, long bytes )
	{
		Used = (ulong)((long)Used + bytes);
		heapUsed[properties.Type( type ).heapIndex] += bytes;
	}

	/// <summary>
	/// Memory for a buffer or an image. A <paramref name="target"/> (an image the GPU draws or writes into: a view's colour,
	/// depth and storage targets) over a quarter of a small block gets its own allocation rather than room in a large block:
	/// targets come and go with views and their sizes, and the holes they left kept large blocks reserved but mostly empty.
	/// <paramref name="content"/> allocations (what a map loads and frees as a whole: its textures and geometry) share blocks
	/// only with each other: mixed with long-lived resources made meanwhile (a game's targets, tables that grew), those kept
	/// most blocks of an unloaded map's memory from going back.
	/// </summary>
	public Allocation Allocate( in VkMemoryRequirements requirements, MemoryLocation location, bool image, bool target = false, bool content = false )
	{
		LastFailure = null;
		var types = requirements.memoryTypeBits & ordinaryTypes;
		var canFallback = location == MemoryLocation.Device && SystemFallback;
		var system = canFallback ? types & systemTypes : 0;
		var main = location == MemoryLocation.Device && (types & ~systemTypes) != 0 ? types & ~systemTypes : types;
		if ( system == main && !RefuseDeviceLocal ) system = 0;
		var type = FindType( main, location );
		ownAllocation = OwnsAllocation( requirements.size, image, target, content );
		GpuException failed = null;
		GpuException mapFailure = null;
		VkResult? deviceResult = null;

		for ( var fallback = false; ; fallback = true )
		{
			var remaining = fallback ? system : main;
			var candidate = fallback ? FindTypeOrNone( remaining, location ) : type;
			while ( candidate >= 0 )
			{
				try
				{
					if ( RefuseAllForTests || !fallback && location == MemoryLocation.Device && RefuseDeviceLocal )
						throw new GpuException( "vkAllocateMemory (refused for a test)", !fallback && location == MemoryLocation.Device ? VkResult.ErrorOutOfDeviceMemory : VkResult.ErrorOutOfHostMemory );

					var allocation = Allocate( requirements, image, target, candidate, content, !fallback && system != 0, fallback );
					if ( fallback ) lock ( allocationLock ) SystemFallbackBytes += (long)allocation.Size;
					return allocation;
				}
				catch ( GpuException e ) when ( e.Result is (int)VkResult.ErrorOutOfDeviceMemory or (int)VkResult.ErrorOutOfHostMemory or (int)VkResult.ErrorMemoryMapFailed )
				{
					failed = e;
					if ( e.Result == (int)VkResult.ErrorMemoryMapFailed ) mapFailure ??= e;
				}

				remaining &= ~(1u << candidate);
				candidate = FindTypeOrNone( remaining, location );
			}

			if ( fallback || system == 0 ) break;
			deviceResult = (VkResult)failed.Result;
		}

		// The caller reports the failed request with its resource information.
		LastFailure = new AllocationFailure( deviceResult ?? (VkResult)failed.Result, deviceResult is null ? null : (VkResult)failed.Result, ownAllocation );
		System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( mapFailure ?? failed );
		return default;
	}

	/// <summary>Why the calling thread's last allocation failed for good (out of memory), for its report.</summary>
	[ThreadStatic] internal static AllocationFailure? LastFailure;

	/// <summary>An allocation out of memory: what video memory (or the memory asked for) said, what the system memory retry said (null when none was tried), and whether it would have been its own allocation.</summary>
	internal readonly record struct AllocationFailure( VkResult DeviceResult, VkResult? FallbackResult, bool Dedicated );

	/// <summary>For tests: every allocation fails as out of memory, the system memory retry too.</summary>
	internal bool RefuseAllForTests { get; set; }

	// Whether the calling thread's last allocation was to be an allocation of its own rather than room in a shared block
	[ThreadStatic] static bool ownAllocation;

	// Allocations over this size get a block of their own
	ulong OwnAbove( bool target, bool content ) => (ShareLargeBlocks && !target && !(content && OwnBigContentImages) ? LargeBlockSize : blockSize) / 4;

	/// <summary>Whether an allocation is made as one of its own (a block of its own) rather than room in a shared block.</summary>
	bool OwnsAllocation( ulong size, bool image, bool target, bool content ) => (!image && (OwnAllocation || OwnsBuffer( size, content ))) || size > OwnAbove( target, content );

	/// <summary>
	/// Size of the large blocks, made only once something needs one: allocations over a quarter of a small block and up to
	/// a quarter of this (a streamed texture's mips, a page of vertices) share them instead of each being the driver's.
	/// </summary>
	public const ulong LargeBlockSize = 128ul << 20;

	/// <summary>
	/// Whether an empty block of a kind is made ahead on a worker once the last one is taken (on), so the next allocation
	/// that needs a block finds one rather than waiting for the driver. Off makes blocks where they're needed.
	/// </summary>
	public bool MakeBlocksAhead { get; init; } = true;

	/// <summary><see cref="MakeBlocksAhead"/> for every allocator, for comparisons.</summary>
	public static bool BlocksAhead { get; set; } = true;

	/// <summary>
	/// Whether images over a quarter of a small block share large blocks (the default), or each is its own allocation
	/// (<c>BOREALIS_LARGE_BLOCKS=0</c>, for comparisons). Their own made about 35 of a Construct reload's 250 driver
	/// allocations; with draining, large blocks reserve no more video memory once a map is loaded.
	/// </summary>
	public static bool LargeBlocks { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_LARGE_BLOCKS" ) != "0";

	/// <summary><see cref="LargeBlocks"/> for this allocator.</summary>
	public bool ShareLargeBlocks { get; init; } = LargeBlocks;

	/// <summary>
	/// Prefer dedicated content images over a quarter of a small block (a map's 2048 textures, 5.4 MiB each).
	/// A loaded Construct left 25–136 MiB free in its large content blocks, versus about 150 more driver calls when
	/// dedicated. Reuse any shared space that already fits; when native allocation slots are under pressure, open a
	/// large content block if the heap can afford it. Render targets still use the small-block threshold.
	/// </summary>
	public bool OwnBigContentImages { get; init; }

	/// <summary><see cref="OwnBigContentImages"/> for a device's allocator: on, or off with <c>BOREALIS_SHARED_CONTENT_IMAGES=1</c>, for comparisons.</summary>
	public static bool BigContentImagesOwn { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_SHARED_CONTENT_IMAGES" ) != "1";

	/// <summary>Blocks asked of the driver so far (<c>vkAllocateMemory</c>), shared and dedicated.</summary>
	public long DriverAllocations => System.Threading.Interlocked.Read( ref driverAllocations );

	/// <summary>Blocks given back to the driver so far (<c>vkFreeMemory</c>).</summary>
	public long DriverFrees => System.Threading.Interlocked.Read( ref driverFrees );

	long driverFrees;

	long driverAllocations;

	/// <summary><see cref="System.Diagnostics.Stopwatch"/> ticks the driver's allocations took, in all and the longest.</summary>
	public long DriverAllocationTicks => System.Threading.Interlocked.Read( ref driverAllocationTicks );

	/// <inheritdoc cref="DriverAllocationTicks"/>
	public long LongestDriverAllocation => System.Threading.Interlocked.Read( ref longestDriverAllocation );

	long driverAllocationTicks, longestDriverAllocation;

	// Kinds (type, images, large) with a block being made ahead
	readonly HashSet<(int Type, bool Images, bool Large, bool Content, bool Fallback)> makingAhead = new();
	bool disposed;

	// The driver's allocations (vkAllocateMemory, which needs no external lock) are made outside the allocator's lock: a big
	// one takes milliseconds while the driver clears it, and every other thread's allocation waited behind it. A map's
	// first seconds made hundreds, about 2 ms each, nearly 0.5 s of them on the main thread
	/// <summary>
	/// While set on a thread, its allocations only take room in shared blocks that exist: one that would need a new block,
	/// or an allocation of its own, fails with <c>VK_ERROR_FRAGMENTED_POOL</c>. For moving out of a block being drained
	/// (<see cref="Device.Relocate"/>), where a new block would only swap one part-empty block for another.
	/// </summary>
	[ThreadStatic] internal static bool ExistingBlocksOnly;
	[ThreadStatic] internal static MemoryBlock RelocatingFrom;

	ulong blockSerial;

	/// <summary>
	/// While set on a thread, its buffers are allocations of their own (<see cref="OwnBuffer"/>) whatever their size: upload
	/// pages, whose number rises and falls with how many lists a frame records, left 4 MiB holes through shared blocks.
	/// </summary>
	[ThreadStatic] internal static bool OwnAllocation;

	/// <summary>While set on a thread, its allocations that fit a large block share large blocks: upload pages (<see cref="CommandList.SharedPages"/>).</summary>
	[ThreadStatic] internal static bool InLargeBlocks;

	static GpuException NoRoom() => new( "vkAllocateMemory (no room in the blocks there are)", VkResult.ErrorFragmentedPool );

	Allocation Allocate( in VkMemoryRequirements requirements, bool image, bool target, int type, bool content, bool refusable, bool fallback )
	{
		var size = requirements.size;
		var alignment = Math.Max( requirements.alignment, 1 );
		var ownAbove = OwnAbove( target, content );
		if ( image && content && !target && ShareLargeBlocks && OwnBigContentImages && size > ownAbove && size <= LargeBlockSize / 4 )
		{
			lock ( allocationLock )
			{
				// Reuse room we already own even when there is no headroom for another large block.
				if ( (!ExistingBlocksOnly || !fallback) && TryShared( type, image, large: true, content, fallback, size, alignment ) is { } shared )
				{
					ownAllocation = false;
					Allocations++;
					return shared;
				}

				var heap = (int)properties.Type( type ).heapIndex;
				var headroom = HeapBudget( heap ) - NativeHeapUsage( heap ) - heapAllocating[heap];
				if ( ExistingBlocksOnly
					? RelocatingFrom is { Large: true, Dedicated: false }
					: allocationCount >= MaxMemoryAllocations / 2 && headroom >= (long)LargeBlockSize )
				{
					ownAbove = LargeBlockSize / 4;
				}
			}
		}
		if ( ExistingBlocksOnly && (fallback || (!image && OwnsBuffer( size, content )) || size > ownAbove) ) throw NoRoom();
		ownAllocation = size > ownAbove || !image && (OwnAllocation || OwnsBuffer( size, content ));

		// A buffer over a quarter of a small block is its own (a map's vertex and index pages, views' visibility buffers,
		// tables that grow): one still used after what was made beside it has gone doesn't hold a large block
		if ( !image && (OwnAllocation || OwnsBuffer( size, content )) ) return OwnBuffer( type, size, alignment, content, refusable, fallback, ahead: content || OwnAllocation );

		// Anything over a quarter of a large block gets its own allocation, and so does a target too big for a small block: an
		// empty one kept from an image of about its size when there is one (KeepsImageSpare)
		if ( size > ownAbove )
		{
			if ( image && !fallback && ReuseImageAllocations )
			{
				lock ( allocationLock )
				{
					if ( SpareImageAllocation( type, size ) is { } kept )
					{
						Unspare( kept );
						kept.TryAllocate( size, alignment, out var keptOffset, out var keptNode );
						Allocations++;
						ImageAllocationsReused++;
						CountUsed( type, (long)size );
						return new Allocation( kept, keptOffset, size, keptNode );
					}
				}
			}

			var dedicated = NewBlock( type, size, image, content, refusable, AllocationTrace.Dedicated );
			dedicated.Fallback = fallback;
			dedicated.TryAllocate( size, alignment, out var dedicatedOffset, out var dedicatedNode );
			lock ( allocationLock )
			{
				Allocations++;
				Add( dedicated );
				CountUsed( type, (long)size );
			}

			return new Allocation( dedicated, dedicatedOffset, size, dedicatedNode );
		}

		var large = size > blockSize / 4 || (InLargeBlocks && size <= LargeBlockSize / 4);
		var key = (type, image, large, content, fallback);
		ulong freshSize;
		lock ( allocationLock )
		{
			Allocations++;
			while ( true )
			{
				if ( TryShared( type, image, large, content, fallback, size, alignment ) is { } shared ) return shared;

				// One new block of a kind at a time: a thread that finds no room while another thread is making one waits for it
				// and tries again, rather than each making its own. Sixteen recording threads once made sixteen 16 MiB blocks in
				// the same moment, 70-170 ms each in the driver, for room one block had. Never for a block queued ahead on a
				// worker: the thread pool threads waiting for it kept that work item from ever running
				if ( ExistingBlocksOnly || !OneNewBlock || !makingNow.Contains( key ) ) break;
				System.Threading.Monitor.Wait( allocationLock, 50 );
			}

			freshSize = large ? LargeBlockSize : NextBlockSize( type, image, content, fallback, size + alignment, image && !content ? AlignUp( size, alignment ) : 0 );
			if ( !ExistingBlocksOnly ) makingNow.Add( key );
		}

		try
		{
			return AllocateInNewBlock( size, alignment, image, type, content, refusable, fallback, large, freshSize );
		}
		finally
		{
			if ( !ExistingBlocksOnly )
			{
				lock ( allocationLock )
				{
					makingNow.Remove( key );
					System.Threading.Monitor.PulseAll( allocationLock );
				}
			}
		}
	}

	/// <summary>Whether one new shared block of a kind is made at a time (on); <c>BOREALIS_ONE_NEW_BLOCK=0</c> turns it off, for comparisons.</summary>
	public static bool OneNewBlock { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_ONE_NEW_BLOCK" ) != "0";

	// Kinds (type, images, large, content, fallback) a thread is making a shared block of now
	readonly HashSet<(int Type, bool Images, bool Large, bool Content, bool Fallback)> makingNow = new();

	/// <summary>
	/// The result a move out of a block being drained gets while the one block it may make is still being made on a worker
	/// (<see cref="MakeDrainBlock"/>): put the move off and try it again, rather than give the block up.
	/// </summary>
	internal const VkResult DrainBlockComing = VkResult.NotReady;

	static GpuException NotYet() => new( "vkAllocateMemory (the block a drain makes is being made)", DrainBlockComing );

	/// <summary>
	/// Whether the one block a drain may make is made on a worker (on), so the move that needs it (between frames on the
	/// device's frame thread, or the texture streamer's on the main thread) waits a frame or two for it, not for the driver:
	/// one such <c>vkAllocateMemory</c> took 1.2 s on the frame thread 20 s after a Construct load. Off makes it in place. A
	/// device's allocator takes <see cref="DrainBlocksAheadDefault"/>; a standalone one makes it in place, as the tests of
	/// draining need.
	/// </summary>
	public bool MakeDrainBlocksAhead { get; init; }

	/// <summary><see cref="MakeDrainBlocksAhead"/> for a device's allocator: on, or off with <c>BOREALIS_DRAIN_BLOCKS_AHEAD=0</c>, for comparisons.</summary>
	public static bool DrainBlocksAheadDefault { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_DRAIN_BLOCKS_AHEAD" ) != "0";

	Allocation AllocateInNewBlock( ulong size, ulong alignment, bool image, int type, bool content, bool refusable, bool fallback, bool large, ulong freshSize )
	{
		ulong drainGeneration = 0;
		if ( ExistingBlocksOnly )
		{
			// A move out of a large block being drained may make one smaller block, when that was what made draining it worth it
			lock ( allocationLock )
			{
				var key = (type, image, large, content, fallback);
				if ( !kinds.TryGetValue( key, out var draining ) || draining.Draining is null || !draining.DrainMayMake || draining.DrainMade || size > draining.DrainMakes ) throw NoRoom();
				drainGeneration = draining.DrainGeneration;
				if ( MakeDrainBlocksAhead && !disposed )
				{
					if ( !draining.DrainMaking )
					{
						draining.DrainMaking = true;
						MakeDrainBlock( key, drainGeneration, draining.DrainMakes );
					}

					throw NotYet();
				}

				draining.DrainMade = true;
				freshSize = draining.DrainMakes;
			}
		}

		// A new block, made without the lock; another thread (or the one made ahead) may have added one meanwhile, which is
		// tried first, and then this one stays as a spare
		var fresh = NewBlock( type, freshSize, image, content, refusable, large ? AllocationTrace.Large : (byte)0 );
		fresh.Large = large;
		fresh.Content = content;
		fresh.Fallback = fallback;
		lock ( allocationLock )
		{
			Add( fresh );
			if ( drainGeneration != 0 )
			{
				var kind = KindOf( fresh );
				if ( kind.Draining is not null && kind.DrainGeneration == drainGeneration ) kind.MovesInto = fresh;
			}
			if ( TryShared( type, image, large, content, fallback, size, alignment ) is { } placed ) return placed;
			if ( ExistingBlocksOnly ) throw NoRoom();
			throw new GpuException( "A new memory block couldn't fit an allocation" );
		}
	}

	/// <summary>
	/// Make a drain's destination for <paramref name="generation"/> on a worker. A stale result is an ordinary spare.
	/// </summary>
	void MakeDrainBlock( (int Type, bool Images, bool Large, bool Content, bool Fallback) kind, ulong generation, ulong size )
	{
		DrainBlocksAhead++;
		drainBlocksMaking++;
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (allocator, kind, generation, size) = state;
			MemoryBlock block = null;
			try
			{
				block = allocator.NewBlock( kind.Type, size, kind.Images, kind.Content, refusable: true, (byte)(AllocationTrace.Ahead | (kind.Large ? AllocationTrace.Large : 0)) );
				block.Large = kind.Large;
				block.Content = kind.Content;
				block.Fallback = kind.Fallback;
			}
			catch ( GpuException )
			{
				// Out of memory: the next move finds the drain has made its block, and gives the drained one up
			}

			lock ( allocator.allocationLock )
			{
				allocator.drainBlocksMaking--;
				var current = allocator.kinds[kind];
				var same = current.Draining is not null && current.DrainGeneration == generation;
				if ( same )
				{
					current.DrainMaking = false;
					current.DrainMade = true;
				}

				if ( block is null ) return;
				if ( allocator.disposed )
				{
					allocator.FreeBlock( block, counted: false );
					return;
				}

				// Not a load's block: the next drain waits for no quiet after it (Add)
				allocator.Add( block, drainMade: true );
				if ( same ) current.MovesInto = block;
			}
		}, (this, kind, generation, size), preferLocal: false );
	}

	/// <summary>Blocks a drain made on a worker (<see cref="MakeDrainBlocksAhead"/>) so far.</summary>
	public long DrainBlocksAhead { get; private set; }

	// Drains' blocks being made on a worker now
	int drainBlocksMaking;

	/// <summary>
	/// After taking room in <paramref name="taken"/>: when no empty block of its kind is left, make one on a worker (one at a
	/// time per kind). Under the lock.
	/// </summary>
	void MakeAhead( MemoryBlock taken )
	{
		if ( !MakeBlocksAhead || !BlocksAhead || disposed || ExistingBlocksOnly ) return;
		var kind = (taken.TypeIndex, taken.Images, taken.Large, taken.Content, taken.Fallback);
		if ( makingAhead.Contains( kind ) || KindOf( taken ).Spares > 0 ) return;

		makingAhead.Add( kind );
		var size = kind.Large ? LargeBlockSize : NextBlockSize( kind.TypeIndex, kind.Images, kind.Content, kind.Fallback, 0, KindOf( taken ).Unit );
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (allocator, kind, size) = state;
			MemoryBlock block = null;
			try
			{
				block = allocator.NewBlock( kind.TypeIndex, size, kind.Images, kind.Content, refusable: true, (byte)(AllocationTrace.Ahead | (kind.Large ? AllocationTrace.Large : 0)) );
				block.Large = kind.Large;
				block.Content = kind.Content;
				block.Fallback = kind.Fallback;
			}
			catch ( GpuException )
			{
				// Out of memory ahead: the allocation that needs it reports it
			}

			lock ( allocator.allocationLock )
			{
				allocator.makingAhead.Remove( kind );
				if ( block is null ) return;
				if ( allocator.disposed )
				{
					allocator.FreeBlock( block, counted: false );
					return;
				}

				allocator.Add( block );
			}
		}, (this, kind, size), preferLocal: false );
	}

	/// <summary>
	/// Whether a kind's small blocks start small and grow (on): its first is <see cref="FirstBlockSize"/>
	/// (<see cref="FirstReadbackBlockSize"/> for readback memory) and each new one twice its largest, up to
	/// <see cref="BlockSize"/>, so a kind with a little in it (readback buffers, a menu's content) doesn't hold a whole
	/// block. Off makes every small block <see cref="BlockSize"/>, for tests of block placement.
	/// </summary>
	public bool GrowBlocks { get; init; } = true;

	/// <summary>
	/// The most a block of upload pages grows to (<see cref="GrowBlocks"/>; buffers that are content in memory the host sees,
	/// <see cref="CommandList.CreatePage"/>): a 16 MiB one held the few pages steady frames take at the menu after a load had
	/// made it, with no other block of pages to move them into, 14 MiB of it unused. Smaller, the spares in the emptiest go
	/// at a trim (<see cref="Device"/>'s <c>FreeLonePages</c>) and the blocks a load added drain one by one.
	/// </summary>
	public const ulong PageBlockSize = 4ul << 20;

	/// <summary>The first small block of a kind (<see cref="GrowBlocks"/>).</summary>
	public const ulong FirstBlockSize = 2ul << 20, FirstReadbackBlockSize = 1ul << 20;

	/// <summary>
	/// The size of a kind's next small block: twice its largest, from the first size, up to <see cref="BlockSize"/>, and at
	/// least <paramref name="fits"/>; with a <paramref name="unit"/> (<see cref="Kind.Unit"/>), cut to a whole number of
	/// them (<see cref="WholeUnits"/>). Under the lock; allocates nothing.
	/// </summary>
	ulong NextBlockSize( int type, bool image, bool content, bool fallback, ulong fits, ulong unit )
	{
		var next = GrownBlockSize( type, image, content, fallback, fits );
		return GrowBlocks && WholeUnits && unit >= blockSize / 64 && unit <= next ? next / unit * unit : next;
	}

	/// <summary>
	/// Whether a new block of images that aren't content (targets, cube captures) is cut to a whole number of the
	/// allocation that last took an empty one of its kind (on): a map's 128 px cube captures, 1056 KiB each, left 0.53 MiB
	/// of every 16 MiB block they filled unused. Only for allocations of at least a 64th of a block. <c>BOREALIS_WHOLE_UNITS=0</c>
	/// turns it off, for comparisons.
	/// </summary>
	public static bool WholeUnits { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_WHOLE_UNITS" ) != "0";

	static ulong AlignUp( ulong size, ulong alignment ) => (size + alignment - 1) / alignment * alignment;

	ulong GrownBlockSize( int type, bool image, bool content, bool fallback, ulong fits )
	{
		if ( !GrowBlocks ) return blockSize;
		ulong largest = 0;
		if ( kinds.TryGetValue( (type, image, false, content, fallback), out var kind ) )
		{
			foreach ( var block in kind.Blocks ) largest = Math.Max( largest, block.Size );
		}

		var flags = properties.Type( type ).propertyFlags;
		var readback = (flags & Vk.MemoryHostCached) != 0 && (flags & Vk.MemoryDeviceLocal) == 0;
		var most = !image && content && (flags & Vk.MemoryHostVisible) != 0 ? PageBlockSize : blockSize;
		var next = largest == 0 ? (readback ? FirstReadbackBlockSize : FirstBlockSize) : Math.Min( largest * 2, most );
		while ( next < fits && next < most ) next *= 2;
		return Math.Max( Math.Min( next, most ), Math.Min( fits, blockSize ) );
	}

	/// <summary>
	/// Buffers bigger than this (a quarter of a small block) are allocations of their own (<see cref="OwnBuffer"/>). After a
	/// map was unloaded, large blocks were kept by one long-lived buffer each (a growing table, a view's buffer) that had
	/// been placed among the map's.
	/// </summary>
	public ulong OwnBufferSize => blockSize / 4;

	/// <summary>
	/// Whether a buffer of <paramref name="size"/> is an allocation of its own: over <see cref="OwnBufferSize"/> (content's,
	/// and with <see cref="OwnBigBuffers"/> the rest), and one that isn't content at exactly that size too. The GPU-driven
	/// frame's three 4 MiB upload buffers, long-lived, shared, held two 16 MiB blocks that upload pages came and went around,
	/// 19 MiB of them unused with Construct loaded. Upload pages asked into large blocks (<see cref="InLargeBlocks"/>,
	/// <see cref="CommandList.SharedPages"/>) still share at exactly that size.
	/// </summary>
	bool OwnsBuffer( ulong size, bool content ) => size > OwnBufferSize ? content || OwnBigBuffers : size == OwnBufferSize && !content && OwnBigBuffers && !InLargeBlocks;

	/// <summary>
	/// Whether every buffer over <see cref="OwnBufferSize"/> is its own (the default), or only content's (geometry pages)
	/// while the rest share large blocks. Shared, a 4 MiB table held a 128 MiB block at the menu, and views' buffers and
	/// grown tables left 100 MiB free in the two a loaded map had. For comparisons: <c>BOREALIS_SHARED_BIG_BUFFERS=1</c>
	/// shares them.
	/// </summary>
	public static bool OwnBigBuffers { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_SHARED_BIG_BUFFERS" ) != "1";

	// Own buffer sizes with spares being made ahead (how many), and how often each size has been taken
	readonly Dictionary<(int Type, ulong Size), int> makingPagesAhead = new();
	readonly Dictionary<(int Type, ulong Size), int> pageTakes = new();

	/// <summary>
	/// Spares of an own buffer size made ahead after a take found none ready (<see cref="OwnBuffer"/>): a map's loads take
	/// upload and geometry pages in bursts, and one made ahead at a time left most of them to the driver on the thread that
	/// asked (about 350 in the seconds after a load, 0.7-3 ms each). They're spares like any other, freed once unused.
	/// </summary>
	public const int PagesAheadInBurst = 3;

	/// <summary>
	/// A big buffer's own allocation: an empty one of its size kept as a spare (made ahead, or freed and not yet trimmed)
	/// when there is one, else the driver's. With <paramref name="ahead"/> (pages: upload and geometry pages come in
	/// bursts at a few sizes), once a size has been taken before, spares of it are made ahead on a worker: one while takes
	/// find one ready, <see cref="PagesAheadInBurst"/> once one didn't, so a map loading doesn't wait for the driver on the
	/// thread that makes them. Not for other buffers (tables, views' buffers): made once each, two of a size made three
	/// spares that held their memory until trimmed.
	/// </summary>
	Allocation OwnBuffer( int type, ulong size, ulong alignment, bool content, bool refusable, bool fallback, bool ahead )
	{
		lock ( allocationLock )
		{
			Allocations++;
			if ( pageSpares.TryGetValue( (type, size, fallback), out var ready ) && ready.Count != 0 )
			{
				var block = ready[^1];
				Unspare( block );
				block.TryAllocate( size, alignment, out var spareOffset, out var spareNode );
				CountUsed( type, (long)size );
				if ( !fallback && ahead ) PageTaken( type, size, content, refusable, ready: true );
				return new Allocation( block, spareOffset, size, spareNode );
			}
		}

		var page = NewBlock( type, size, image: false, content, refusable, AllocationTrace.Dedicated );
		page.Reusable = true;
		page.Fallback = fallback;
		page.Content = content;
		page.TryAllocate( size, alignment, out var offset, out var node );
		lock ( allocationLock )
		{
			Add( page );
			CountUsed( type, (long)size );
			if ( !fallback && ahead ) PageTaken( type, size, content, refusable, ready: false );
		}

		return new Allocation( page, offset, size, node );
	}

	/// <summary>
	/// A page of <paramref name="size"/> was taken (a spare <paramref name="ready"/>, or the driver's): once the size has been
	/// taken before, make spares of it ahead, one or <see cref="PagesAheadInBurst"/> with those already kept or being made.
	/// Under the lock.
	/// </summary>
	void PageTaken( int type, ulong size, bool content, bool refusable, bool ready )
	{
		var key = (type, size);
		var takes = pageTakes.GetValueOrDefault( key ) + 1;
		pageTakes[key] = takes;
		if ( takes < 2 || !MakeBlocksAhead || !BlocksAhead || disposed ) return;

		var wanted = ready ? 1 : PagesAheadInBurst;
		for ( var have = SparePages( type, size ) + makingPagesAhead.GetValueOrDefault( key ); have < wanted; have++ )
		{
			makingPagesAhead[key] = makingPagesAhead.GetValueOrDefault( key ) + 1;
			MakePageAhead( type, size, content, refusable );
		}
	}

	/// <summary>Make an empty own buffer allocation of <paramref name="size"/> on a worker and keep it as a spare.</summary>
	void MakePageAhead( int type, ulong size, bool content, bool refusable )
	{
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (allocator, type, size, content, refusable) = state;
			MemoryBlock block = null;
			try
			{
				block = allocator.NewBlock( type, size, image: false, content, refusable, AllocationTrace.Dedicated | AllocationTrace.Ahead );
				block.Reusable = true;
				block.Content = content;
			}
			catch ( GpuException )
			{
				// Out of memory ahead: the allocation that needs it reports it
			}

			lock ( allocator.allocationLock )
			{
				var making = allocator.makingPagesAhead[(type, size)] - 1;
				if ( making > 0 ) allocator.makingPagesAhead[(type, size)] = making;
				else allocator.makingPagesAhead.Remove( (type, size) );
				if ( block is null ) return;
				if ( allocator.disposed )
				{
					allocator.FreeBlock( block, counted: false );
					return;
				}

				allocator.Add( block );
			}
		}, (this, type, size, content, refusable), preferLocal: false );
	}

	// Empty own-buffer allocations of this size; under the lock.
	int SparePages( int type, ulong size, bool fallback = false ) => pageSpares.TryGetValue( (type, size, fallback), out var ready ) ? ready.Count : 0;

	/// <summary>
	/// Whether an image's own allocation that empties is kept as a spare for a while (on), for the next image of about its
	/// size, rather than given back to the driver at once: the texture streamer swaps a map's big textures for copies with
	/// more or fewer mips in the seconds after a load, each its own allocation, and every swap freed one and asked the
	/// driver for another. Kept up to <see cref="ImageSparesPerSize"/> of a size and <see cref="ImageSpareBytes"/> in all;
	/// <see cref="Trim"/> frees them like any spare. A device's allocator takes <see cref="ImageAllocationReuse"/>; a standalone
	/// one gives them back at once.
	/// </summary>
	public bool ReuseImageAllocations { get; init; }

	/// <summary><see cref="ReuseImageAllocations"/> for a device's allocator: on, or off with <c>BOREALIS_REUSE_IMAGE_ALLOCATIONS=0</c>, for comparisons.</summary>
	public static bool ImageAllocationReuse { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_REUSE_IMAGE_ALLOCATIONS" ) != "0";

	/// <summary>Spare image allocations kept of one size, and bytes of them in all (<see cref="ReuseImageAllocations"/>).</summary>
	public const int ImageSparesPerSize = 4;

	/// <inheritdoc cref="ImageSparesPerSize"/>
	public const ulong ImageSpareBytes = 256ul << 20;

	/// <summary>How much bigger than an image a spare allocation it takes may be: a sixteenth.</summary>
	const ulong ImageSpareSlack = 16;

	/// <summary>Image allocations that took a spare (<see cref="ReuseImageAllocations"/>) so far.</summary>
	public long ImageAllocationsReused { get; private set; }

	// Bytes of image allocations kept as spares
	ulong imageSpareBytes;

	/// <summary>The smallest spare image allocation of <paramref name="type"/> that holds <paramref name="size"/> with at most <see cref="ImageSpareSlack"/> over; under the lock.</summary>
	MemoryBlock SpareImageAllocation( int type, ulong size )
	{
		var spares = imageSpares[type];
		if ( spares is null ) return null;
		int first = 0, end = spares.Count;
		while ( first < end )
		{
			var middle = first + (end - first) / 2;
			if ( spares.Keys[middle] < size ) first = middle + 1;
			else end = middle;
		}
		return first < spares.Count && spares.Keys[first] - size <= size / ImageSpareSlack ? spares.Values[first][^1] : null;
	}

	/// <summary>Whether an image's own allocation that emptied is kept as a spare (<see cref="ReuseImageAllocations"/>); under the lock.</summary>
	bool KeepsImageSpare( MemoryBlock block )
	{
		if ( !ReuseImageAllocations || block.Fallback || disposed || imageSpareBytes + block.Size > ImageSpareBytes ) return false;
		return imageSpares[block.TypeIndex] is not { } bySize || !bySize.TryGetValue( block.Size, out var same ) || same.Count < ImageSparesPerSize;
	}

	/// <summary>Room in the fullest shared block of its kind with room, so the emptier ones drain; under the lock.</summary>
	Allocation? TryShared( int type, bool image, bool large, bool content, bool fallback, ulong size, ulong alignment )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			return FindShared( type, image, large, content, fallback, size, alignment );
		}
		finally
		{
			SharedLookups++;
			SharedLookupTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
		}
	}

	/// <summary>Shared-block lookups (<see cref="TryShared"/>) so far, and the <see cref="System.Diagnostics.Stopwatch"/> ticks they took under the lock.</summary>
	public long SharedLookups { get; private set; }

	/// <inheritdoc cref="SharedLookups"/>
	public long SharedLookupTicks { get; private set; }

	/// <summary>Frees so far, and the <see cref="System.Diagnostics.Stopwatch"/> ticks their blocks took to give the range back.</summary>
	public long Releases { get; private set; }

	/// <inheritdoc cref="Releases"/>
	public long ReleaseTicks { get; private set; }

	Allocation? FindShared( int type, bool image, bool large, bool content, bool fallback, ulong size, ulong alignment )
	{
		if ( !kinds.TryGetValue( (type, image, large, content, fallback), out var kind ) ) return null;

		// A move out of a draining block never fills an empty one: that block would only be the next to drain. But for the
		// one block the drain may make, when an empty one of that size is kept as a spare (one drained just before)
		var spareMayTake = ExistingBlocksOnly && kind.Draining is not null && kind.DrainMayMake && !kind.DrainMade;
		MemoryBlock best = null;
		var bestNode = -1;
		var classes = kind.FitMask & (~0ul << System.Numerics.BitOperations.Log2( size ));
		while ( classes != 0 )
		{
			var bucket = System.Numerics.BitOperations.TrailingZeroCount( classes );
			classes &= classes - 1;
			for ( var block = kind.Fits[bucket]; block is not null; block = block.FitNext )
			{
				if ( ReferenceEquals( block, RelocatingFrom ) ) continue;
				if ( best is not null && (block.Used < best.Used || block.Used == best.Used && block.Serial > best.Serial) ) continue;
				if ( block.Used == 0 )
				{
					if ( ExistingBlocksOnly && block != kind.MovesInto && !(spareMayTake && block.Size == kind.DrainMakes) ) continue;
					if ( !ExistingBlocksOnly && ReservedForDrain( kind, block ) ) continue;
				}
				if ( block.LargestFree < size ) continue;
				var candidate = block.Find( size, alignment );
				if ( candidate < 0 ) continue;
				best = block;
				bestNode = candidate;
			}
		}

		if ( ExistingBlocksOnly && best is { Used: 0 } && best != kind.MovesInto )
		{
			kind.DrainMade = true;
			kind.MovesInto = best;
		}

		if ( best is null ) return null;
		var empty = best.Used == 0;
		if ( empty ) Unspare( best );
		var offset = best.Take( bestNode, size, alignment );
		UpdateFit( kind, best );
		CountUsed( type, (long)size );
		if ( empty && image && !content ) kind.Unit = AlignUp( size, alignment );

		// Only when an empty block was taken: made ahead whenever a kind had no spare, each allocation into a part-used block
		// made one again once the last had been trimmed, and a loaded map kept an empty block of every kind it allocated in
		// (up to 330 MiB of video memory)
		if ( empty ) MakeAhead( best );
		return new Allocation( best, offset, size, bestNode );
	}

	static bool ReservedForDrain( Kind kind, MemoryBlock block ) => kind.Draining is not null && kind.DrainMade && block == kind.MovesInto;

	static void RemoveFit( Kind kind, MemoryBlock block )
	{
		var bucket = block.FitClass;
		if ( bucket < 0 ) return;
		if ( block.FitPrevious is { } previous ) previous.FitNext = block.FitNext;
		else kind.Fits[bucket] = block.FitNext;
		if ( block.FitNext is { } next ) next.FitPrevious = block.FitPrevious;
		if ( kind.Fits[bucket] is null ) kind.FitMask &= ~(1ul << bucket);
		block.FitPrevious = block.FitNext = null;
		block.FitClass = -1;
	}

	static void UpdateFit( Kind kind, MemoryBlock block )
	{
		var hole = block.Draining ? 0 : block.LargestFree;
		var bucket = hole == 0 ? -1 : System.Numerics.BitOperations.Log2( hole );
		if ( bucket == block.FitClass ) return;
		RemoveFit( kind, block );
		if ( bucket < 0 ) return;
		if ( kind.Fits[bucket] is { } head ) head.FitPrevious = block;
		block.FitNext = kind.Fits[bucket];
		kind.Fits[bucket] = block;
		kind.FitMask |= 1ul << bucket;
		block.FitClass = bucket;
	}

	public void Free( in Allocation allocation )
	{
		if ( allocation.Block is null ) return;

		lock ( allocationLock )
		{
			var block = allocation.Block;
			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			block.Release( allocation.Node );
			if ( !block.Dedicated ) UpdateFit( KindOf( block ), block );
			ReleaseTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
			Releases++;
			CountUsed( block.TypeIndex, -(long)allocation.Size );
			if ( block.Fallback ) SystemFallbackBytes -= (long)allocation.Size;

			// Dedicated blocks go at once, but for one big buffer's of each size and a few images' kept as spares for a while
			// (Trim); shared ones once empty, keeping one spare per kind for a while
			if ( block.Dedicated && block.Reusable && SparePages( block.TypeIndex, block.Size, block.Fallback ) == 0 ) KeepSpare( block );
			else if ( block.Dedicated && block.Images && block.Used == 0 && KeepsImageSpare( block ) ) KeepSpare( block );
			else if ( block.Dedicated || (block.Used == 0 && HasSpare( block ) && !ReservedForDrain( KindOf( block ), block )) )
			{
				Remove( block );
				FreeBlock( block );
			}
			else if ( block.Used == 0 ) KeepSpare( block );
		}
	}

	/// <summary>
	/// The most spares one <see cref="Trim"/> frees (a device's: <see cref="DeviceSparesFreedPerTrim"/>; a standalone one's, all
	/// that are due); the rest wait for the next frames. Spares a load left expired together,
	/// and the driver's frees of them (on a worker, but serialized in the driver with presents and other allocations) went
	/// in one burst.
	/// </summary>
	public int SparesFreedPerTrim { get; init; } = int.MaxValue;

	/// <summary><see cref="SparesFreedPerTrim"/> for a device's allocator.</summary>
	public const int DeviceSparesFreedPerTrim = 2;

	/// <summary>
	/// Move on to <paramref name="newFrame"/>: free the empty blocks kept as spares for <see cref="SpareFrames"/> frames, up
	/// to <see cref="SparesFreedPerTrim"/>. Once per frame; allocates nothing.
	/// </summary>
	public void Trim( ulong newFrame )
	{
		lock ( allocationLock )
		{
			frame = newFrame;
			var freed = 0;
			for ( int i = spares.Count - 1; i >= 0 && freed < SparesFreedPerTrim; i-- )
			{
				var block = spares[i];
				if ( !block.Dedicated && ReservedForDrain( KindOf( block ), block ) ) continue;
				if ( frame - block.EmptySince < SpareFrames || !KeptLongEnough( block.EmptySinceTicks ) ) continue;
				Remove( block );
				FreeBlock( block );
				freed++;
			}

			if ( Defragment && frame % DrainCheckFrames == 0 ) ChooseDraining();
		}
	}

	/// <summary>
	/// Whether part-empty blocks of content images are drained (on), once no block has been made for <see cref="QuietFrames"/>:
	/// one block of a kind at a time, the emptiest under
	/// <see cref="DrainBelow"/> full whose contents fit in the free room of the kind's other blocks, takes nothing new while
	/// what's in it that can be made again elsewhere is (the texture streamer moves its textures,
	/// <see cref="Device.InDrainingBlock"/>), so it empties and goes back to the driver.
	/// </summary>
	public bool Defragment { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_DEFRAGMENT" ) != "0";

	/// <summary>How full a content block may be to be drained into the room its kind has.</summary>
	public const double DrainBelow = 0.5;

	/// <summary>
	/// Whether content image blocks over <see cref="DrainBelow"/> full are compacted (on): once their kind has a block and a
	/// quarter free in all, the emptiest is drained into the others' room and one new block of its size, which the next ones
	/// drained fill. Streaming leaves each block of a loaded map's textures a few holes the size of the mips it gave up, too
	/// small for the textures there are (Construct: 30-42 MiB over 52 blocks); moved, the textures pack tight, and every few
	/// blocks drained one goes back. A move is a copy on the GPU (the texture streamer's). <c>BOREALIS_COMPACT_CONTENT=0</c>
	/// turns it off, for comparisons.
	/// </summary>
	public bool CompactContent { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_COMPACT_CONTENT" ) != "0";

	/// <summary>
	/// How full a block that isn't content may be to be drained: any, as long as the kind's other blocks have room for what
	/// it holds and a block's worth is free in all. A move costs a copy and one wait for the GPU between frames, not a
	/// texture's rebuild, and what these blocks hold (cube captures, targets, tables) leaves them part-used, not near empty.
	/// </summary>
	public const double MoveBelow = 1.0;

	/// <summary>
	/// The size of the one block moves out of a large block being drained may make (<see cref="ChooseDraining"/>), or twice it
	/// when that holds what doesn't fit the others' room and this doesn't: the last large block a map's load filled was left a
	/// third full (85 MiB free in Construct's) with no room elsewhere but for a 64 MiB block.
	/// </summary>
	public const ulong DrainBlockSize = 32ul << 20;

	/// <summary>Frames a block is drained for before it's left as it is (what's left in it can't move), and not tried again for <see cref="DrainRetryFrames"/>.</summary>
	public const ulong DrainFrames = 900, DrainRetryFrames = 3600;

	const ulong DrainCheckFrames = 30;

	/// <summary>Blocks drained so far: begun, emptied, and given up on.</summary>
	public long DrainsBegun { get; private set; }

	/// <inheritdoc cref="DrainsBegun"/>
	public long DrainsEmptied { get; private set; }

	/// <inheritdoc cref="DrainsBegun"/>
	public long DrainsAbandoned { get; private set; }

	/// <summary>Frames without a new block before blocks are drained: while a map loads, blocks fill and empty by themselves.</summary>
	public const ulong QuietFrames = 120;

	/// <summary>Seconds without a new block of a kind before its blocks are drained, as well as <see cref="QuietFrames"/>.</summary>
	public double QuietSeconds { get; set; } = 2;


	// Under the lock; allocates nothing
	void ChooseDraining()
	{
		foreach ( var (key, kind) in kinds )
		{
			if ( kind.Draining is { } draining )
			{
				if ( frame - draining.DrainFrame < DrainFrames ) continue;

				// What's left can't move (textures that don't stream): leave it, and try it again much later
				StopDrain( draining );
				draining.DrainFrame = frame + DrainRetryFrames;
				DrainsAbandoned++;
				continue;
			}

			// Per kind: upload memory makes and frees blocks all the time, which says nothing about images or device buffers
			// In frames and in time: the menu runs at a thousand frames a second, where 120 frames is a blink of a load
			var quiet = frame - kind.LastNewBlock >= QuietFrames && System.Diagnostics.Stopwatch.GetElapsedTime( kind.LastNewBlockTicks ).TotalSeconds >= QuietSeconds;
			if ( !quiet || !Movable( key.Type, key.Images, key.Content ) || key.Fallback || kind.Blocks.Count == 0 ) continue;

			ulong free = 0;
			foreach ( var block in kind.Blocks )
			{
				if ( block.Used != 0 ) free += block.Size - block.Used;
			}

			MemoryBlock emptiest = null;
			var emptiestPacks = true;
			var emptiestCompacts = false;
			// Bound placement predictions independently from the number of blocks. Rotate first candidates over time.
			const int maxPredictions = 4;
			var start = kind.PackStart % kind.Blocks.Count;
			kind.PackStart = (start + maxPredictions) % kind.Blocks.Count;
			var predictions = 0;
			for ( int i = 0; i < kind.Blocks.Count; i++ )
			{
				var block = kind.Blocks[(start + i) % kind.Blocks.Count];
				if ( block.Used == 0 || block.Pinned || block.NoRoom || frame < block.DrainFrame ) continue;
				if ( emptiest is not null && emptiestPacks && block.Used >= emptiest.Used ) continue;

				// A content block over half full is compacted (CompactContent) once its kind has a block and a quarter free. The
				// block the moves before made is what the next drains fill, not drained itself while that goes on
				var compacting = key.Content && CompactContent && free >= block.Size + block.Size / 4;
				var compacts = key.Content && block.Used > block.Size * DrainBelow;
				if ( (compacts && !compacting) || (compacting && block == kind.MovesInto) ) continue;
				if ( !key.Content && block.Used > block.Size * MoveBelow ) continue;

				// What the device moves is made again at once, all of it or none: only a block whose contents would pack into the
				// others' room (making the copies to find out costs the frame a driver call per resource), or into one smaller
				// block of their own. One that packs is taken before one that needs a block made, then the emptiest
				var packs = key.Content && !compacts;
				if ( !key.Content && predictions < maxPredictions && free - (block.Size - block.Used) >= block.Used )
				{
					predictions++;
					packs = PacksElsewhere( kind, block );
				}
				if ( !packs && !compacts && SmallerBlockFor( block, 0 ) == 0 ) continue;
				if ( emptiest is not null && (packs == emptiestPacks ? block.Used >= emptiest.Used : !packs) ) continue;
				emptiest = block;
				emptiestPacks = packs;
				emptiestCompacts = compacts;
			}

			// None: the part-used block with the most to give back may drain into one block the size of what it holds (TailDrain)
			if ( emptiest is null )
			{
				if ( TailFor( kind ) is not { } tail ) continue;
				kind.DrainMayMake = true;
				kind.DrainMakes = TailBlockFor( tail );
				kind.DrainMade = false;
				StartDrain( kind, tail );
				TailDrains++;
				continue;
			}

			// Only when the rest of the kind has room for what it holds (moves never make a block), and the kind has a block's
			// worth free in all, so emptying one leaves fewer. A block whose contents fit in the others' room and one smaller
			// block (with a quarter to spare for what doesn't pack) is worth it too: 128 MiB back for 32, or for 64, and a
			// small block a load grew to 16 MiB that's left holding a menu's 3 for one of 4
			var elsewhere = free - (emptiest.Size - emptiest.Used);
			var mayMake = false;
			if ( !emptiestPacks || elsewhere < emptiest.Used || free < emptiest.Size )
			{
				var makes = emptiestCompacts ? emptiest.Size : SmallerBlockFor( emptiest, emptiestPacks ? elsewhere : 0 );
				if ( makes == 0 ) continue;
				mayMake = true;
				kind.DrainMakes = makes;
			}

			kind.DrainMayMake = mayMake;
			kind.DrainMade = false;
			StartDrain( kind, emptiest );
		}
	}

	/// <summary>
	/// The one block a drain of <paramref name="block"/> may make, when the room elsewhere in its kind
	/// (<paramref name="elsewhere"/>) isn't enough: the smallest that holds what doesn't fit there with a quarter to spare,
	/// from <see cref="DrainBlockSize"/> for a large block and <see cref="FirstBlockSize"/> for a small one, and at most half
	/// the block, so draining it gives back at least as much as it makes; 0 for none. Allocates nothing.
	/// </summary>
	ulong SmallerBlockFor( MemoryBlock block, ulong elsewhere )
	{
		for ( var makes = block.Large ? DrainBlockSize : FirstBlockSize; makes <= block.Size / 2; makes *= 2 )
		{
			if ( (elsewhere + makes) * 4 >= block.Used * 5 ) return makes;
		}

		return 0;
	}

	/// <summary>
	/// Whether a kind's part-used small block that no other drain takes may be drained into one new block just the size of
	/// what it holds (on), when that gives back at least <see cref="TailGain"/> or an eighth of it. A kind's blocks fill one
	/// after another, and what a loaded map had left was each kind's last block part-used with less than a block free in
	/// all, which nothing drained: Construct's views and cube captures 4.4 MiB short of a 16 MiB block, the GPU-driven
	/// tables 5-7 MiB, content images 2-4 MiB in each of a few. Each such drain gives back more than it makes, so they
	/// end. <c>BOREALIS_TAIL_DRAIN=0</c> turns it off, for comparisons.
	/// </summary>
	public bool TailDrain { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_TAIL_DRAIN" ) != "0";

	/// <summary>The least a drain into a block the size of what it holds (<see cref="TailDrain"/>) gives back, and the size its block is rounded up to.</summary>
	public const ulong TailGain = 2ul << 20, TailRounding = 1ul << 20;

	/// <summary>Drains into a block the size of what the drained one held (<see cref="TailDrain"/>) so far.</summary>
	public long TailDrains { get; private set; }

	/// <summary>
	/// The size of the block a drain of <paramref name="block"/> into one of its own size makes (<see cref="TailDrain"/>):
	/// what it holds and a sixteenth for alignment, rounded up to <see cref="TailRounding"/>; 0 when that doesn't give back
	/// <see cref="TailGain"/> and an eighth of the block, or for a large block. Allocates nothing.
	/// </summary>
	ulong TailBlockFor( MemoryBlock block )
	{
		if ( !TailDrain || block.Large || block.Dedicated || block.Used == 0 ) return 0;
		var makes = (block.Used + block.Used / 16 + TailRounding - 1) & ~(TailRounding - 1);
		return makes + Math.Max( TailGain, block.Size / 8 ) <= block.Size ? makes : 0;
	}

	/// <summary>The part-used block of a kind whose drain into one of its own size gives back most (<see cref="TailBlockFor"/>), or null; under the lock.</summary>
	MemoryBlock TailFor( Kind kind )
	{
		MemoryBlock tail = null;
		ulong most = 0;
		foreach ( var block in kind.Blocks )
		{
			if ( block.Used == 0 || block.Pinned || block.Draining || block == kind.MovesInto || frame < block.DrainFrame ) continue;
			var makes = TailBlockFor( block );
			if ( makes == 0 || block.Size - makes <= most ) continue;
			tail = block;
			most = block.Size - makes;
		}

		return tail;
	}

	readonly List<ulong> packSizes = new();
	readonly List<(ulong Offset, ulong Size)> packRanges = new();

	/// <summary>
	/// Whether what <paramref name="candidate"/> holds would fit in the free room of its kind's other part-used blocks,
	/// largest first, each at the first range that holds it at a cautious alignment (64 KiB for images of that size or
	/// more, 4 KiB for smaller ones, 256 bytes for buffers). A guess the copies then prove; under the lock, allocates nothing
	/// once its scratch has room.
	/// </summary>
	bool PacksElsewhere( Kind kind, MemoryBlock candidate )
	{
		packSizes.Clear();
		packRanges.Clear();
		candidate.CollectSizes( packSizes );
		foreach ( var block in kind.Blocks )
		{
			if ( block != candidate && !block.Draining && block.Used != 0 ) block.CollectFree( packRanges );
		}

		packSizes.Sort();
		for ( int i = packSizes.Count - 1; i >= 0; i-- )
		{
			var size = packSizes[i];
			var alignment = !candidate.Images ? 256ul : size >= 65536 ? 65536ul : 4096ul;
			var placed = false;
			for ( int r = 0; r < packRanges.Count && !placed; r++ )
			{
				var (offset, length) = packRanges[r];
				var start = (offset + alignment - 1) & ~(alignment - 1);
				if ( start + size > offset + length ) continue;
				packRanges[r] = (start + size, offset + length - start - size);
				placed = true;
			}

			if ( !placed ) return false;
		}

		return true;
	}

	/// <summary>
	/// Whether blocks of a kind can be drained: content images (the texture streamer moves them) and, with
	/// <see cref="Relocation"/>, device buffers and images in video memory that aren't content (the device moves them in
	/// place between frames, <see cref="Device"/>'s relocation).
	/// </summary>
	bool Movable( int type, bool images, bool content )
	{
		if ( content ) return images;
		if ( !Relocation || (properties.Type( type ).propertyFlags & Vk.MemoryDeviceLocal) == 0 ) return false;
		return images ? RelocateImages : RelocateBuffers;
	}

	/// <summary>
	/// Whether blocks of device buffers and images that aren't content are drained too, by moving what's in them in place
	/// (on). <c>BOREALIS_RELOCATE=0</c> turns it off, for comparisons.
	/// </summary>
	public static bool Relocation { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_RELOCATE" ) != "0";

	/// <summary>Which of <see cref="Relocation"/>'s kinds are drained: device buffers, and images.</summary>
	public bool RelocateBuffers { get; set; } = true;

	/// <inheritdoc cref="RelocateBuffers"/>
	public bool RelocateImages { get; set; } = true;

	// Under the lock
	void StartDrain( Kind kind, MemoryBlock block )
	{
		block.Draining = true;
		kind.DrainGeneration++;
		kind.DrainMaking = false;
		UpdateFit( kind, block );
		block.DrainFrame = frame;
		kind.Draining = block;
		Owner?.Breadcrumb( block.Content ? "drain of a content block begins, KiB used:" : "drain of a block begins, KiB used:", (long)(block.Used >> 10) );
		drainingCount++;
		if ( !block.Content ) drainingToMove++;
		DrainsBegun++;
	}

	// Under the lock: a block stops draining, emptied or not
	void StopDrain( MemoryBlock block )
	{
		block.Draining = false;
		drainingCount--;
		if ( !block.Content ) drainingToMove--;
		var kind = KindOf( block );
		if ( kind.Draining == block ) kind.Draining = null;
		UpdateFit( kind, block );
	}

	/// <summary>Whether a block that isn't content (which the device moves, not the streamer) is being drained.</summary>
	public bool AnyDrainingToMove => System.Threading.Volatile.Read( ref drainingToMove ) > 0;

	int drainingToMove;

	/// <summary>The blocks that aren't content being drained, into <paramref name="into"/>; allocates nothing past its room.</summary>
	internal void DrainingToMove( List<MemoryBlock> into )
	{
		lock ( allocationLock )
		{
			foreach ( var kind in kinds.Values )
			{
				if ( kind.Draining is { Content: false } block ) into.Add( block );
			}
		}
	}

	/// <summary>Every block and what's allocated in it, for diagnostics; allocates.</summary>
	internal List<MemoryMapBlock> Map()
	{
		var map = new List<MemoryMapBlock>();
		var ranges = new List<(ulong Offset, ulong Size)>();
		lock ( allocationLock )
		{
			foreach ( var block in blocks )
			{
				ranges.Clear();
				block.CollectAllocated( ranges );
				ranges.Sort();

				var allocations = new (long, long)[ranges.Count];
				for ( int i = 0; i < ranges.Count; i++ ) allocations[i] = ((long)ranges[i].Offset, (long)ranges[i].Size);

				map.Add( new MemoryMapBlock
				{
					Size = (long)block.Size,
					Used = (long)block.Used,
					LargestFree = (long)block.LargestFree,
					Images = block.Images,
					Dedicated = block.Dedicated,
					Content = block.Content,
					Fallback = block.Fallback,
					Allocations = allocations,
				} );
			}
		}

		return map;
	}

	/// <summary>What the allocations in <paramref name="block"/> hold (<see cref="SetOwner"/>), into <paramref name="owners"/>.</summary>
	internal void CollectOwners( MemoryBlock block, List<ulong> owners )
	{
		lock ( allocationLock ) block.CollectOwners( owners );
	}

	/// <summary>Never drain the block <paramref name="allocation"/> is in: it holds something that can't move.</summary>
	public void Pin( in Allocation allocation )
	{
		if ( allocation.Block is null ) return;
		lock ( allocationLock ) allocation.Block.Pinned = true;
	}

	/// <summary>Note what <paramref name="allocation"/> holds, so moving out of a block being drained can find it.</summary>
	public void SetOwner( in Allocation allocation, ulong owner )
	{
		if ( allocation.Block is null ) return;
		lock ( allocationLock ) allocation.Block.SetOwner( allocation.Node, owner );
	}

	/// <summary>Stop draining <paramref name="block"/>: something in it can't move. Not tried again for <see cref="DrainRetryFrames"/>.</summary>
	internal void Abandon( MemoryBlock block )
	{
		lock ( allocationLock )
		{
			if ( !block.Draining ) return;
			StopDrain( block );
			block.DrainFrame = frame + DrainRetryFrames;
			DrainsAbandoned++;
		}
	}

	/// <summary>For tests: drain <paramref name="block"/> now, as <see cref="Trim"/> would pick it.</summary>
	internal void Drain( MemoryBlock block )
	{
		lock ( allocationLock )
		{
			var kind = KindOf( block );
			if ( block.Dedicated || block.Draining || kind.Draining is not null ) return;
			StartDrain( kind, block );
		}
	}

	/// <summary>For tests: stop draining <paramref name="block"/>.</summary>
	internal void Undrain( MemoryBlock block )
	{
		lock ( allocationLock ) EndDrain( block );
	}

	/// <summary>
	/// Stop draining the block <paramref name="allocation"/> is in, as <see cref="Trim"/> does when it hasn't emptied in
	/// <see cref="DrainFrames"/>: something in it has no room elsewhere.
	/// </summary>
	public void Abandon( in Allocation allocation )
	{
		lock ( allocationLock )
		{
			var block = allocation.Block;
			if ( block is not { Draining: true } ) return;
			var couldMake = KindOf( block ).DrainMayMake;
			StopDrain( block );

			// One drained into the others' room that had none for what's in it is tried at the next look as a drain into a
			// block of its own (TailDrain), not the same again later: a content block under half full is taken to pack into
			// the others' room, and Construct's 14 MiB one holding 4.7 MiB of 1 MiB textures was given up every 3600 frames
			// while their holes were all smaller
			block.NoRoom = true;
			block.DrainFrame = frame + (couldMake ? DrainRetryFrames : DrainCheckFrames);
			DrainsAbandoned++;
		}
	}

	/// <summary>Whether any block is being drained.</summary>
	public bool AnyDraining => System.Threading.Volatile.Read( ref drainingCount ) > 0;

	/// <summary>Whether a content block (which the texture streamer moves textures out of) is being drained.</summary>
	public bool AnyDrainingContent => System.Threading.Volatile.Read( ref drainingCount ) > System.Threading.Volatile.Read( ref drainingToMove );

	int drainingCount;

	/// <summary>Whether <paramref name="allocation"/> is in a block being drained, so it should be made again elsewhere.</summary>
	public bool Draining( in Allocation allocation ) => allocation.Block is { Draining: true };

	bool HasSpare( MemoryBlock empty ) => KindOf( empty ).Spares > (empty.Spare ? 1 : 0);

	/// <summary>A block from the driver, not yet in <see cref="blocks"/> (<see cref="Add"/>): made without the lock.</summary>
	MemoryBlock NewBlock( int type, ulong size, bool image, bool content, bool refusable, byte trace = 0 )
	{
		var heap = (int)properties.Type( type ).heapIndex;
		var ahead = (trace & AllocationTrace.Ahead) != 0;
		ReserveNative( heap, size, content, refusable, ahead );
		System.Threading.Interlocked.Increment( ref driverAllocations );
		var info = new VkMemoryAllocateInfo
		{
			sType = VkStructureType.MemoryAllocateInfo,
			allocationSize = size,
			memoryTypeIndex = (uint)type,
		};

		// Buffers' blocks with device addresses, for the device-loss report's buffer ranges (DeviceAddresses)
		var addressFlags = new VkMemoryAllocateFlagsInfo { sType = VkStructureType.MemoryAllocateFlagsInfo, flags = Vk.MemoryAllocateDeviceAddress };
		if ( DeviceAddresses && !image ) info.pNext = &addressFlags;

		ulong memory;
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var allocated = false;
		try
		{
			using var profile = Owner is { } owner ? owner.AllocateMemoryZone() : default;
			using var watched = Owner is { } device ? device.Enter( "vkAllocateMemory" ) : default;
			var result = vk.vkAllocateMemory( vk.Device, &info, null, &memory );

			if ( !ahead && result is (VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorOutOfHostMemory) && (FreeSpares( heap, (long)size ) || FreeingBytes( heap ) > 0) )
			{
				FinishReleases();
				result = vk.vkAllocateMemory( vk.Device, &info, null, &memory );
			}

			result.Check( "vkAllocateMemory" );
			allocated = true;
		}
		finally
		{
			FinishAllocation( heap, size, allocated );
		}
		Owner?.Breadcrumb( image ? "vkAllocateMemory for images, KiB:" : "vkAllocateMemory, KiB:", (long)(size >> 10) );
		var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
		System.Threading.Interlocked.Add( ref driverAllocationTicks, ticks );
		long longest;
		while ( ticks > (longest = System.Threading.Interlocked.Read( ref longestDriverAllocation )) && System.Threading.Interlocked.CompareExchange( ref longestDriverAllocation, ticks, longest ) != longest ) { }

		var block = new MemoryBlock( size, (trace & AllocationTrace.Dedicated) != 0 ) { Memory = memory, TypeIndex = type, Images = image, DeviceLocal = (properties.Type( type ).propertyFlags & Vk.MemoryDeviceLocal) != 0 };
		if ( AllocationTrace.Enabled ) AllocationTrace.Note( false, size, type, (byte)(trace | (image ? AllocationTrace.Image : 0) | (content ? AllocationTrace.Content : 0)), frame, start, ticks );

		// Expose only coherent mappings: buffer Map and direct writes don't own a flush/invalidate lifetime.
		const uint hostMappable = Vk.MemoryHostVisible | Vk.MemoryHostCoherent;
		if ( (properties.Type( type ).propertyFlags & hostMappable) == hostMappable )
		{
			void* mapped = null;
			var mapping = FailMapsForTests != VkResult.Success ? FailMapsForTests : vk.vkMapMemory( vk.Device, memory, 0, Vk.WholeSize, 0, &mapped );

			// Nothing has the block yet: its memory goes back before the failure is thrown
			if ( mapping != VkResult.Success )
			{
				FreeMemory( memory, heap, (long)size, queued: false );
				System.Threading.Interlocked.Increment( ref driverFrees );
				mapping.Check( "vkMapMemory" );
			}

			block.Mapped = (nint)mapped;
		}

		return block;
	}

	// Reclaim at most one allocation's worth from the affected heap before a native retry.
	bool FreeSpares( int heap, long bytes )
	{
		lock ( allocationLock ) return FreeSparesLocked( heap, bytes );
	}

	// Under the lock
	bool FreeSparesLocked( int heap, long bytes )
	{
		var candidates = heap < 0 ? spares : heapSpares[heap];
		if ( candidates is null ) return false;
		var freed = false;
		for ( int i = candidates.Count - 1; i >= 0 && bytes > 0; i-- )
		{
			var block = candidates[i];
			if ( !block.Dedicated && ReservedForDrain( KindOf( block ), block ) ) continue;
			bytes -= (long)block.Size;
			Remove( block );
			FreeBlock( block );
			freed = true;
		}

		return freed;
	}

	/// <summary>A result mapping a new block takes in place of calling <c>vkMapMemory</c> while it isn't success, for the tests.</summary>
	internal VkResult FailMapsForTests { get; set; }

	/// <summary>Keep a block made by <see cref="NewBlock"/>; under the lock. <paramref name="drainMade"/>: the block a drain made on a worker.</summary>
	void Add( MemoryBlock block, bool drainMade = false )
	{
		block.Serial = ++blockSerial;
		block.AllIndex = blocks.Count;
		blocks.Add( block );
		if ( !block.Dedicated )
		{
			var kind = KindOf( block );
			block.KindIndex = kind.Blocks.Count;
			kind.Blocks.Add( block );
			UpdateFit( kind, block );
		}
		if ( block.Used == 0 ) KeepSpare( block );
		Reserved += block.Size;
		var heap = (int)properties.Type( block.TypeIndex ).heapIndex;
		heapReserved[heap] += (long)block.Size;
		lock ( allocationLock ) LatchPeak( heap );

		// Only shared blocks: allocations of their own (big streamed textures, upload pages) come and go all the time and
		// leave no holes, and counting them kept blocks from ever draining while textures streamed. Nor the one block moves
		// out of a block being drained make: that's draining, not a load, and the next drain waits for no quiet after it
		if ( !block.Dedicated && !ExistingBlocksOnly && !drainMade )
		{
			var kind = KindOf( block );
			kind.LastNewBlock = frame;
			kind.LastNewBlockTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		}
	}

	/// <summary>Take a block out of the lists before it's freed; under the lock.</summary>
	void Remove( MemoryBlock block )
	{
		SwapRemove( blocks, block.AllIndex ).AllIndex = block.AllIndex;
		Unspare( block );
		EndDrain( block );
		if ( !block.Dedicated )
		{
			var kind = KindOf( block );
			SwapRemove( kind.Blocks, block.KindIndex ).KindIndex = block.KindIndex;
			RemoveFit( kind, block );
			if ( kind.MovesInto == block ) kind.MovesInto = null;
		}
	}

	static MemoryBlock SwapRemove( List<MemoryBlock> list, int index )
	{
		var last = list[^1];
		list[index] = last;
		list.RemoveAt( list.Count - 1 );
		return last;
	}

	// A drained block emptied (or went): it takes allocations again
	void EndDrain( MemoryBlock block )
	{
		if ( !block.Draining ) return;
		StopDrain( block );
		DrainsEmptied++;
	}

	/// <summary>The shared blocks of a block's kind; under the lock.</summary>
	/// <summary>
	/// Whether the spare upload pages in <paramref name="block"/> (<paramref name="spare"/> bytes, the largest
	/// <paramref name="largest"/>) may go, to be made again in the room the other part-used blocks of its kind have: when it
	/// holds nothing but pages (<paramref name="pages"/> bytes of them, spare or in use), is at most a quarter full, and the
	/// others' largest free ranges hold the spares. Its used bytes when they may, else null (<see cref="Device"/>'s
	/// FreeLonePages takes the emptiest). Allocates nothing.
	/// </summary>
	internal ulong? PagesMayMove( MemoryBlock block, ulong pages, ulong spare, ulong largest )
	{
		lock ( allocationLock )
		{
			if ( block.Dedicated || block.Draining || block.Used == 0 || block.Used != pages || block.Used > block.Size / 4 ) return null;
			ulong room = 0, widest = 0;
			foreach ( var other in KindOf( block ).Blocks )
			{
				if ( other == block || other.Used == 0 || other.Draining ) continue;
				var free = other.LargestFree;
				room += free;
				widest = Math.Max( widest, free );
			}

			return room >= spare && widest >= largest ? block.Used : null;
		}
	}

	Kind KindOf( MemoryBlock block )
	{
		var key = (block.TypeIndex, block.Images, block.Large, block.Content, block.Fallback);
		if ( !kinds.TryGetValue( key, out var kind ) ) kinds[key] = kind = new Kind();
		return kind;
	}

	/// <summary>An empty block kept as a spare from now, until <see cref="Trim"/> frees it or something takes it; under the lock.</summary>
	void KeepSpare( MemoryBlock block )
	{
		EndDrain( block );
		block.EmptySince = frame;
		block.EmptySinceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		if ( block.Spare ) return;
		block.Spare = true;
		block.SpareIndex = spares.Count;
		var heap = properties.Type( block.TypeIndex ).heapIndex;
		var onHeap = heapSpares[heap] ??= new();
		block.HeapSpareIndex = onHeap.Count;
		onHeap.Add( block );
		spares.Add( block );
		if ( !block.Dedicated ) KindOf( block ).Spares++;
		else
		{
			List<MemoryBlock> matching;
			if ( block.Images )
			{
				imageSpareBytes += block.Size;
				var bySize = imageSpares[block.TypeIndex] ??= new();
				if ( !bySize.TryGetValue( block.Size, out matching ) ) bySize.Add( block.Size, matching = RentSpareList() );
			}
			else
			{
				var key = (block.TypeIndex, block.Size, block.Fallback);
				if ( !pageSpares.TryGetValue( key, out matching ) ) pageSpares.Add( key, matching = RentSpareList() );
			}
			block.SizeSpareIndex = matching.Count;
			matching.Add( block );
		}
	}

	List<MemoryBlock> RentSpareList() => spareLists.TryPop( out var list ) ? list : new();

	void Unspare( MemoryBlock block )
	{
		if ( !block.Spare ) return;
		block.Spare = false;
		SwapRemove( spares, block.SpareIndex ).SpareIndex = block.SpareIndex;
		SwapRemove( heapSpares[properties.Type( block.TypeIndex ).heapIndex], block.HeapSpareIndex ).HeapSpareIndex = block.HeapSpareIndex;
		if ( !block.Dedicated ) KindOf( block ).Spares--;
		else if ( block.Images )
		{
			imageSpareBytes -= block.Size;
			var bySize = imageSpares[block.TypeIndex];
			var matching = bySize[block.Size];
			SwapRemove( matching, block.SizeSpareIndex ).SizeSpareIndex = block.SizeSpareIndex;
			if ( matching.Count == 0 )
			{
				bySize.Remove( block.Size );
				spareLists.Push( matching );
			}
		}
		else
		{
			var key = (block.TypeIndex, block.Size, block.Fallback);
			var matching = pageSpares[key];
			SwapRemove( matching, block.SizeSpareIndex ).SizeSpareIndex = block.SizeSpareIndex;
			if ( matching.Count == 0 )
			{
				pageSpares.Remove( key );
				spareLists.Push( matching );
			}
		}
	}

	void FreeBlock( MemoryBlock block, bool counted = true )
	{
		System.Threading.Interlocked.Increment( ref driverFrees );
		Owner?.Breadcrumb( block.Images ? "driver block for images let go, KiB:" : "driver block let go, KiB:", (long)(block.Size >> 10) );

		// Freeing memory unmaps it. The block is in no list any more, so nothing reads or maps it: the driver's free (slow, and
		// made under the lock on whichever thread let the block go, the frame thread's frame start mostly) goes to a worker,
		// but while disposing, which frees the rest at once
		var heap = (int)properties.Type( block.TypeIndex ).heapIndex;
		if ( disposed ) FreeMemory( block.Memory, heap, (long)block.Size, queued: false );
		else
		{
			// Still the driver's until it's freed: the heap's peak counts it until then (PeakUsage), so a new block made meanwhile
			// is seen on top of it
			var bytes = (long)block.Size;
			heapFreeing[heap] += bytes;
			releasing.Enqueue( (block.Memory, heap, bytes) );
			if ( System.Threading.Interlocked.Exchange( ref releaserQueued, 1 ) == 0 ) System.Threading.ThreadPool.UnsafeQueueUserWorkItem( releaser ??= new Releaser( this ), preferLocal: false );
		}

		if ( AllocationTrace.Enabled ) AllocationTrace.Note( true, block.Size, block.TypeIndex, (byte)((block.Images ? AllocationTrace.Image : 0) | (block.Content ? AllocationTrace.Content : 0) | (block.Large ? AllocationTrace.Large : 0) | (block.Dedicated ? AllocationTrace.Dedicated : 0)), frame, System.Diagnostics.Stopwatch.GetTimestamp(), 0 );
		if ( !counted ) return;
		Reserved -= block.Size;
		heapReserved[properties.Type( block.TypeIndex ).heapIndex] -= (long)block.Size;
	}

	// A block's memory the worker frees: no longer the heap's once the driver has it back
	void FreeQueued( (ulong Memory, int Heap, long Bytes) queued )
		=> FreeMemory( queued.Memory, queued.Heap, queued.Bytes, queued: true );

	void FreeMemory( ulong memory, int heap, long bytes, bool queued )
	{
		lock ( allocationLock ) changingMemory++;
		try
		{
			using var watched = Owner is { } device ? device.Enter( "vkFreeMemory" ) : default;
			vk.vkFreeMemory( vk.Device, memory, null );
		}
		finally
		{
			lock ( allocationLock )
			{
				heapNative[heap] -= bytes;
				if ( queued ) heapFreeing[heap] -= bytes;
				allocationCount--;
				memoryChanges++;
				changingMemory--;
			}
		}
	}

	// Blocks' memory waiting for the driver's free on a worker (FreeBlock), and whether the worker is queued
	readonly System.Collections.Concurrent.ConcurrentQueue<(ulong Memory, int Heap, long Bytes)> releasing = new();
	int releaserQueued, releasesRunning;
	Releaser releaser;
	long freesOnWorker;

	/// <summary>Driver frees the worker made (<see cref="FreeBlock"/>), for the tests.</summary>
	internal long DriverFreesOnWorker => System.Threading.Interlocked.Read( ref freesOnWorker );

	sealed class Releaser( MemoryAllocator allocator ) : System.Threading.IThreadPoolWorkItem
	{
		public void Execute() => allocator.ReleaseQueued();
	}

	/// <summary>For tests: blocks queued for the driver's free stay queued (counted as the heap's, <see cref="PeakUsage"/>) until <see cref="ReleaseHeldForTests"/>.</summary>
	internal bool HoldReleasesForTests { get; set; }

	/// <summary>For tests: free what <see cref="HoldReleasesForTests"/> held.</summary>
	internal void ReleaseHeldForTests()
	{
		HoldReleasesForTests = false;
		while ( releasing.TryDequeue( out var queued ) ) FreeQueued( queued );
	}

	/// <summary>Bytes of a heap's blocks queued for the driver's free and not freed yet.</summary>
	internal long FreeingBytes( int heap ) => System.Threading.Interlocked.Read( ref heapFreeing[heap] );

	void ReleaseQueued()
	{
		if ( HoldReleasesForTests )
		{
			System.Threading.Volatile.Write( ref releaserQueued, 0 );
			return;
		}

		System.Threading.Interlocked.Increment( ref releasesRunning );
		try
		{
			while ( true )
			{
				while ( releasing.TryDequeue( out var queued ) )
				{
					var count = System.Threading.Interlocked.Read( ref freesOnWorker );
					Owner?.Breadcrumb( "vkFreeMemory on a worker begins, frees there so far:", count );
					FreeQueued( queued );
					System.Threading.Interlocked.Increment( ref freesOnWorker );
					Owner?.Breadcrumb( "vkFreeMemory on a worker done, frees there so far:", count + 1 );
				}

				System.Threading.Volatile.Write( ref releaserQueued, 0 );

				// One queued after the last dequeue and before the flag cleared found it set: take it here
				if ( releasing.IsEmpty || System.Threading.Interlocked.Exchange( ref releaserQueued, 1 ) != 0 ) return;
			}
		}
		finally
		{
			System.Threading.Interlocked.Decrement( ref releasesRunning );
		}
	}

	/// <summary>Wait for the driver's frees handed to the worker; any still queued are freed here. For disposing and the tests.</summary>
	internal void FinishReleases()
	{
		while ( releasing.TryDequeue( out var queued ) ) FreeQueued( queued );
		while ( System.Threading.Volatile.Read( ref releasesRunning ) > 0 || System.Threading.Volatile.Read( ref releaserQueued ) != 0 && !releasing.IsEmpty ) System.Threading.Thread.Sleep( 1 );
		while ( releasing.TryDequeue( out var queued ) ) FreeQueued( queued );
	}

	/// <summary>Stop and join the allocator's native work before its owner tears down resources.</summary>
	internal void StopWorkers()
	{
		// Blocks being made ahead finish first: the device must outlive their allocations
		lock ( allocationLock ) disposed = true;
		FinishReleases();
		while ( true )
		{
			lock ( allocationLock )
			{
				if ( makingAhead.Count == 0 && makingPagesAhead.Count == 0 && drainBlocksMaking == 0 ) break;
			}

			System.Threading.Thread.Sleep( 1 );
		}
	}

	public void Dispose()
	{
		StopWorkers();

		lock ( allocationLock )
		{
			foreach ( var block in blocks ) FreeBlock( block );
			blocks.Clear();
		}
	}
}
