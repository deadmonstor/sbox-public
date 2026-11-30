using System.Runtime.CompilerServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// Progress markers (<see cref="DeviceOptions.ProgressMarkers"/>): each list takes a slot of two words in host memory when it
/// begins, and every marker it records writes its number into both, one as the GPU's front end reaches it and one once the
/// work before it has finished. After the device is lost the words say how far the GPU got in each list.
/// </summary>
public sealed unsafe partial class Device
{
	// An in-flight list owns its slot until it is known complete (or discarded).
	const int MarkerSlots = 4096;

	bool bufferMarkers;
	BufferHandle markerBuffer;
	uint* markerWords;
	ulong markerVkBuffer;
	long nextMarkerSlot;
	readonly MarkerTrail[] markerTrails = new MarkerTrail[MarkerSlots];

	// Names a slot keeps of its markers: the first this many, in a window of one array made with the slots (lists of names
	// per slot grew as lists reached them, allocating in every frame until each slot had been through the longest lists)
	const int NamedMarkers = 128;
	string[] markerNames;

	/// <summary>
	/// A slot's list and how many markers it has written: marker n is named at <c>n - 1</c> of the slot's window. Only the
	/// thread recording the slot's list writes it, the count after the name; a loss report reads it.
	/// </summary>
	sealed class MarkerTrail
	{
		public string List;
		public int Count;

		// Which list began in the slot (the slots' count when it took it: ids rise with every list), the frame it began in,
		// and the queue it was submitted to once it was (set as it's submitted, read by a loss report)
		public long Id;
		public ulong Frame;
		public QueueType Queue;
		public bool Submitted;
		public bool Held;
		public int InUse;

		// Pipelines bound in it, the last PipelinesKept in a ring of the slot's window (NotePipeline)
		public int PipelineCount;
	}

	// Names of the pipelines each slot's list bound: the last this many, in one array made with the slots
	const int PipelinesKept = 8;
	string[] markerPipelines;

	/// <summary>A list with marker slot <paramref name="slot"/> bound a pipeline: kept for the loss report (a store, nothing made).</summary>
	internal void NotePipeline( int slot, string name )
	{
		var trail = markerTrails[slot];
		markerPipelines[slot * PipelinesKept + (trail.PipelineCount & (PipelinesKept - 1))] = name;
		trail.PipelineCount++;
	}

	/// <summary>The pipelines a slot's list bound, oldest first, the last <see cref="PipelinesKept"/>: "a, b (12 bound)".</summary>
	internal string DescribePipelines( int slot )
	{
		var trail = markerTrails[slot];
		var count = Volatile.Read( ref trail.PipelineCount );
		if ( count == 0 ) return null;
		var names = new List<string>();
		for ( var i = Math.Max( count - PipelinesKept, 0 ); i < count; i++ ) names.Add( markerPipelines[slot * PipelinesKept + (i & (PipelinesKept - 1))] ?? "(unnamed)" );
		return $"{string.Join( ", ", names )}{(count > PipelinesKept ? $" (the last {PipelinesKept} of {count} bound)" : "")}";
	}

	string MarkerName( int slot, uint n ) => n > NamedMarkers ? "(unnamed)" : markerNames[slot * NamedMarkers + (int)n - 1];

	/// <summary>Whether lists write progress markers: into host memory (VK_AMD_buffer_marker), as NVIDIA checkpoints, or both.</summary>
	internal bool ProgressMarkers => markerNames != null;

	/// <summary>Whether markers are written into host memory (VK_AMD_buffer_marker), which says how far the GPU got in each list.</summary>
	internal bool MarkerWords => markerWords != null;

	/// <summary>Whether markers are NVIDIA checkpoints too (VK_NV_device_diagnostic_checkpoints): the last each GPU stage reached.</summary>
	internal bool Checkpoints => checkpoints && markerNames != null;

	bool checkpoints;

	bool passMarkers;

	/// <summary>Whether labels write progress markers too (<see cref="DeviceOptions.PassProgressMarkers"/>), not just lists' ends.</summary>
	internal bool PassMarkers => passMarkers && ProgressMarkers;

	void CreateMarkers()
	{
		var words = bufferMarkers && Vk.vkCmdWriteBufferMarkerAMD != null;
		if ( !words && !checkpoints ) return;
		if ( words )
		{
			markerBuffer = CreateBuffer( new BufferInfo { Size = MarkerSlots * 8, Memory = MemoryLocation.Readback, Name = "Progress markers" } );
			markerWords = (uint*)Unsafe.AsPointer( ref Map( markerBuffer )[0] );
			markerVkBuffer = Get( markerBuffer ).Buffer;
			new Span<uint>( markerWords, MarkerSlots * 2 ).Clear();
		}

		for ( int i = 0; i < MarkerSlots; i++ ) markerTrails[i] = new MarkerTrail();
		markerNames = new string[MarkerSlots * NamedMarkers];
		markerPipelines = new string[MarkerSlots * PipelinesKept];
	}

	/// <summary>Lists that took a marker slot so far, and those of them submitted.</summary>
	internal long MarkerLists => Volatile.Read( ref nextMarkerSlot );

	long markerListsSubmitted;

	/// <summary>Whether a list is held for a future submission, rather than sent to Vulkan.</summary>
	internal void MarkerListHeld( int slot, bool held )
	{
		if ( slot >= 0 ) Volatile.Write( ref markerTrails[slot].Held, held );
	}

	/// <summary>A list with a marker slot reached its native queue.</summary>
	internal void MarkerListSubmitted( int slot, QueueType queue )
	{
		if ( slot < 0 ) return;
		var trail = markerTrails[slot];
		trail.Queue = queue;
		trail.Held = false;
		Volatile.Write( ref trail.Submitted, true );
		Interlocked.Increment( ref markerListsSubmitted );
	}

	/// <summary>The next slot for a list beginning, cleared.</summary>
	internal int TakeMarkerSlot( string list )
	{
		var id = Interlocked.Increment( ref nextMarkerSlot );
		var slot = (int)(id % MarkerSlots);
		var trail = markerTrails[slot];
		if ( Interlocked.CompareExchange( ref trail.InUse, 1, 0 ) != 0 ) return -1;
		Volatile.Write( ref trail.Id, 0 );
		if ( markerWords != null )
		{
			Volatile.Write( ref markerWords[slot * 2], 0 );
			Volatile.Write( ref markerWords[slot * 2 + 1], 0 );
		}

		trail.List = list;
		trail.Frame = FrameNumber;
		trail.Submitted = false;
		trail.Held = false;
		trail.PipelineCount = 0;
		Volatile.Write( ref trail.Count, 0 );
		Volatile.Write( ref trail.Id, id );

		return slot;
	}

	internal void ReleaseMarkerSlot( int slot )
	{
		if ( slot >= 0 ) Volatile.Write( ref markerTrails[slot].InUse, 0 );
	}

	/// <summary>Record marker <paramref name="name"/> in <paramref name="list"/>'s slot.</summary>
	internal void WriteMarker( nint list, int slot, string name )
	{
		var trail = markerTrails[slot];
		var number = (uint)trail.Count + 1;
		if ( number <= NamedMarkers ) markerNames[slot * NamedMarkers + (int)number - 1] = name;
		Volatile.Write( ref trail.Count, (int)number );

		// VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT as the front end reaches it, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT once the work before it is done
		if ( markerWords != null )
		{
			Vk.vkCmdWriteBufferMarkerAMD( list, 0x1, markerVkBuffer, (ulong)slot * 8, number );
			Vk.vkCmdWriteBufferMarkerAMD( list, 0x2000, markerVkBuffer, (ulong)slot * 8 + 4, number );
		}

		// Use the list id, not its reusable slot. Old checkpoints then cannot name a different list.
		if ( checkpoints && number <= ushort.MaxValue ) Vk.vkCmdSetCheckpointNV( list, (void*)(((ulong)trail.Id << 16) | number) );
	}

	/// <summary>Set a slot's words as a GPU that stopped in its list leaves them (tests).</summary>
	internal void SetMarkerProgress( int slot, uint reached, uint done )
	{
		if ( markerWords == null ) return;
		Volatile.Write( ref markerWords[slot * 2], reached );
		Volatile.Write( ref markerWords[slot * 2 + 1], done );
	}

	/// <summary>Whether the GPU started a slot's list but didn't finish it: past its first marker, short of its last.</summary>
	internal bool MarkersPartway( int slot )
	{
		if ( !MarkerWords || slot < 0 ) return false;
		var done = Volatile.Read( ref markerWords[slot * 2 + 1] );
		var reached = Volatile.Read( ref markerWords[slot * 2] );
		return reached > 0 && done < Volatile.Read( ref markerTrails[slot].Count );
	}

	/// <summary>How far the GPU got in a slot's list: "reached 12/40, done 11/40 (after 'Opaque Forward', in 'Static World Overlays')".</summary>
	internal string DescribeMarkers( int slot )
	{
		if ( !MarkerWords || slot < 0 ) return "";
		var reached = Volatile.Read( ref markerWords[slot * 2] );
		var done = Volatile.Read( ref markerWords[slot * 2 + 1] );
		var count = Volatile.Read( ref markerTrails[slot].Count );
		if ( done == count && reached == count ) return $" [markers {count}/{count}]";
		string Name( uint n ) => n >= 1 && n <= count ? $"'{MarkerName( slot, n )}'" : "none";
		return $" [markers reached {reached}/{count}, done {done}/{count}: done to {Name( done )}, first not done {Name( done + 1 )}, reached {Name( reached )}, next {Name( reached + 1 )}]";
	}
}
