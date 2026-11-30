using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// Transforms and per-view instance IDs (<c>sbox/transform.slangh</c>). Views reference entries through <c>ids[first + i]</c>.
/// See <c>docs/reference/rendering.md</c>.
/// <para>
/// Rigid meshes keep an entry between frames, in a slot that stays theirs while they're drawn, rewritten only when the world's
/// entry version for them changes (<see cref="KeptSlotFor"/>), and aggregates a run of them, one per fragment
/// (<see cref="KeptRunFor"/>); the GPU buffers get only the kept entries written since each was last current. Everything
/// else - skinned bones, custom objects, draw tints, debug tints - is written each frame, into the frame's entries after
/// the kept ones (<see cref="FrameBase"/>).
/// </para>
/// </summary>
internal sealed class TransformBuffer : IDisposable
{
	/// <summary>
	/// One instance: row-major 3x4 transform and instance data.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Entry
	{
		public Vector4 Row0;
		public Vector4 Row1;
		public Vector4 Row2;
		public float Alpha;
		public uint TintRgb888;

		/// <summary>A skinned base entry's first vertex in the vertex cache; a kept rigid entry's frame it got its owner (<see cref="Previous"/>).</summary>
		public uint VertexCacheOffset;

		/// <summary>
		/// Nonzero enables skinning with this many weights; bone matrices start two entries later.
		/// </summary>
		public uint BlendWeightCount;
	}

	static readonly int EntrySize = Marshal.SizeOf<Entry>();

	GpuBuffer<Entry>[] buffers;

	/// <summary>
	/// The frame each of <see cref="buffers"/> was last current for.
	/// </summary>
	int[] bufferFrames;
	int ring;
	bool uploadPending;

	readonly UploadRing<uint> idRing = new( "Borealis instance ids", GpuBuffer.UsageFlags.Vertex );
	Entry[] entries = new Entry[256];
	uint[] ids = new uint[256];
	int idPrefixLength, idPrefixVersion;

	/// <summary>
	/// First instance ID of each aggregate's fragment run, by world index and stamped with the frame that wrote it.
	/// Shared by the passes using this buffer, never by another render system drawing the same world.
	/// </summary>
	(int Generation, int FirstInstancePlusOne)[] aggregateInstances = [];
	(int Version, int FirstInstancePlusOne)[] residentAggregateInstances = [];
	int residentAggregateVersion;

	/// <summary>
	/// Uploaded instance IDs. Owned here to avoid the scenesystem's fixed capacity.
	/// </summary>
	public GpuBuffer<uint> InstanceIds => idRing.Current;

	/// <summary>
	/// Frame entries written this frame.
	/// </summary>
	public int Count { get; private set; }

	/// <summary>
	/// Instance ids written this frame.
	/// </summary>
	public int InstanceCount { get; private set; }

	/// <summary>
	/// The buffer this frame's entries went into, after <see cref="Upload"/>.
	/// </summary>
	public GpuBuffer<Entry> Current { get; private set; }

	/// <summary>
	/// Last frame's buffer, or null: kept slots hold the same object in both while their owner stamps agree
	/// (<see cref="Entry.VertexCacheOffset"/>), and skinned base entries name theirs (<see cref="AddSkinned"/>).
	/// </summary>
	public GpuBuffer<Entry> Previous { get; private set; }

	/// <summary>
	/// Globally unique frame generation, preventing slot reuse across cameras' buffers.
	/// </summary>
	public int Generation { get; private set; }

	static int lastGeneration;

	/// <summary>
	/// The first frame entry's slot: the kept entries come first, and their number only changes between frames.
	/// </summary>
	public int FrameBase => keptCapacity;

	/// <summary>
	/// The world the frame draws, whose indices key its objects' frame entries: an object another world holds as a
	/// sub-world's has another index there (<see cref="RenderObject.IndexIn"/>).
	/// </summary>
	public RenderWorld World
	{
		get;
		set
		{
			if ( ReferenceEquals( field, value ) ) return;
			field = value;
			ResetKept();
			skins = [];
			skinRanges.Clear();
			previousSkinRanges.Clear();
		}
	}

	public void Clear()
	{
		Count = 0;
		InstanceCount = 0;
		idPrefixLength = 0;
		residentAggregateVersion = 0;
		(previousSkinRanges, skinRanges) = (skinRanges, previousSkinRanges);
		skinRanges.Clear();
		previousSkinRange = 0;
		Generation = Interlocked.Increment( ref lastGeneration );

		if ( buffers is null )
		{
			var slots = RenderHost.Current.DeviceIfAny?.FrameSlots ?? 3;
			buffers = new GpuBuffer<Entry>[slots];
			bufferFrames = new int[slots];
			bufferFrameBases = new int[slots];
			dirty = new List<int>[slots];
			for ( int i = 0; i < slots; i++ ) dirty[i] = [];
		}
		frame++;
		dirty[frame % dirty.Length].Clear();
		if ( wanted > 0 ) GrowKept( wanted );
		wanted = 0;
		if ( wantedRuns.Count > 0 ) MakeRuns();
		if ( frame % SweepInterval == 0 ) Sweep();
	}

	// Kept entries, by slot, and whose each is, and the frame it was last drawn in
	Entry[] kept = [];
	RenderObject[] owners = [];
	int[] used = [];
	int keptCapacity;

	/// <summary>
	/// By slot: the length of the run that starts there (<see cref="KeptRunFor"/>), -1 for a run's later slots, 0 for a
	/// slot of its own. A run's first slot says when it was last drawn for all of it.
	/// </summary>
	int[] runs = [];

	/// <summary>
	/// Objects drawn this frame that wanted a run of kept slots: made before the next frame.
	/// </summary>
	readonly List<(RenderObject Owner, int Index, int Count)> wantedRuns = new();

	/// <summary>
	/// Kept slots runs can take, as ranges in slot order, neighbours merged: runs given back and the slots made for runs. A run
	/// takes the smallest range it fits in, and what's left of that stays free.
	/// </summary>
	readonly List<(int Start, int Length)> freeRanges = new();

	// Slots no one has, as a stack
	int[] free = [];
	int freeCount;

	/// <summary>
	/// Each object's kept slot and the entry version it holds, by world index. The slot is the object's while
	/// <see cref="owners"/> says so.
	/// </summary>
	(int Slot, int Version)[] keptByIndex = [];

	/// <summary>
	/// Objects drawn this frame that wanted a kept slot when none was free: the slots made before the next frame.
	/// </summary>
	int wanted;

	/// <summary>
	/// This buffer's frames and the kept slots written in each in-flight frame (with the most recent write per slot).
	/// </summary>
	int frame;
	List<int>[] dirty;
	int[] dirtyFrames = [];

	/// <summary>
	/// Frames a kept slot can go undrawn before it's given back, and how often to look for those.
	/// </summary>
	internal const int SlotLifetime = 256;
	const int SweepInterval = 64;

	/// <summary>
	/// Kept slots made so far and kept entries written, for the tests.
	/// </summary>
	internal int KeptCapacity => keptCapacity;
	internal int KeptWrites { get; private set; }

	/// <summary>
	/// A rigid object's kept entry, by its world index: its slot, rewritten only when <paramref name="version"/> isn't the one it
	/// holds. An object without one takes a free slot, or this frame a frame entry when there's none, and a slot is made for it
	/// before the next frame. Reads nothing of the object while its entry is current.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public int KeptSlotFor( int index, MeshObject obj, in Matrix m, int version )
	{
		if ( (uint)index >= (uint)keptByIndex.Length ) Array.Resize( ref keptByIndex, Math.Max( index + 1, keptByIndex.Length * 2 ) );

		ref var keep = ref keptByIndex[index];
		var slot = keep.Slot;
		if ( (uint)slot < (uint)keptCapacity && owners[slot] == obj && runs[slot] == 0 )
		{
			if ( keep.Version != version )
			{
				Write( slot, m, obj.Tint );
				keep.Version = version;
			}

			used[slot] = frame;
			return slot;
		}

		if ( (uint)slot < (uint)keptCapacity && owners[slot] == obj && runs[slot] > 0 && used[slot] != frame )
			ReleaseRun( slot );

		if ( freeCount == 0 )
		{
			if ( ObjectSlot( obj ).Generation != Generation ) wanted++;
			return SlotFor( obj, m, obj.Tint );
		}

		slot = free[--freeCount];
		owners[slot] = obj;
		used[slot] = frame;
		kept[slot].VertexCacheOffset = (uint)frame;
		keep = (slot, version);
		Write( slot, m, obj.Tint );
		return slot;
	}

	void Write( int slot, in Matrix m, Color tint )
	{
		kept[slot] = MakeEntry( m, tint ) with { VertexCacheOffset = kept[slot].VertexCacheOffset };
		MarkDirty( slot );
	}

	/// <summary>
	/// An object's run of <paramref name="count"/> kept entries, by its world index (an aggregate's, a slot per fragment in
	/// order): its first slot, with <paramref name="write"/> set when <paramref name="version"/> isn't the one the entries
	/// hold, for the caller to rewrite them (<see cref="WriteKept(int, in Matrix3x4, Color)"/>). -1 when it has none yet: the caller writes frame
	/// entries this frame, and the run is made before the next.
	/// </summary>
	public int KeptRunFor( int index, RenderObject obj, int count, int version, out bool write )
	{
		if ( (uint)index >= (uint)keptByIndex.Length ) Array.Resize( ref keptByIndex, Math.Max( index + 1, keptByIndex.Length * 2 ) );

		ref var keep = ref keptByIndex[index];
		var slot = keep.Slot;
		if ( (uint)slot < (uint)keptCapacity && owners[slot] == obj && runs[slot] > 0 )
		{
			if ( runs[slot] == count )
			{
				write = keep.Version != version;
				keep.Version = version;
				used[slot] = frame;
				return slot;
			}

			// Its length changed (instances added or taken away): the old run is given back now rather than when it's swept, so
			// an object whose count changes every frame holds one run, not one per length it had. Nothing reads it this frame,
			// and frames in flight read their own buffers.
			ReleaseRun( slot );
		}
		else if ( (uint)slot < (uint)keptCapacity && owners[slot] == obj && runs[slot] == 0 && used[slot] != frame )
		{
			UnpinResidentSlot( slot );
			owners[slot] = null;
			free[freeCount++] = slot;
		}

		write = false;
		if ( count > 0 ) wantedRuns.Add( (obj, index, count) );
		return -1;
	}

	/// <summary>Write a kept entry of a run from a world transform and a tint.</summary>
	public void WriteKept( int slot, in Matrix m, Color tint ) => Write( slot, m, tint );

	/// <summary>Write a kept entry of a run from a transform in native's row layout and a tint.</summary>
	public void WriteKept( int slot, in Matrix3x4 m, Color tint )
	{
		var old = kept[slot];
		var packed = PackRgb888( tint );
		if ( old.VertexCacheOffset != (uint)frame && old.Row0.Equals( m.Row0 ) && old.Row1.Equals( m.Row1 ) && old.Row2.Equals( m.Row2 )
			&& old.Alpha == tint.a && old.TintRgb888 == packed ) return;
		kept[slot] = new Entry { Row0 = m.Row0, Row1 = m.Row1, Row2 = m.Row2, Alpha = tint.a, TintRgb888 = packed, VertexCacheOffset = old.VertexCacheOffset };
		MarkDirty( slot );
	}

	void MarkDirty( int slot )
	{
		if ( dirtyFrames[slot] != frame )
		{
			dirtyFrames[slot] = frame;
			dirty[frame % dirty.Length].Add( slot );
		}
		KeptWrites++;
	}

	/// <summary>
	/// The runs asked for last frame, between frames, each in one piece with no entry written yet: the smallest free range
	/// it fits in, else slots made for runs, by half the kept entries at least. An object's run asked for twice is made once.
	/// </summary>
	void MakeRuns()
	{
		foreach ( var (owner, index, count) in wantedRuns )
		{
			if ( World is { } world && (owner.IndexIn( world ) != index || count != RunLength( owner )) ) continue;
			// Asked for twice in a frame (the resident refresh and a view that draws it itself): made once
			if ( (uint)index < (uint)keptByIndex.Length && keptByIndex[index] is { Version: int.MinValue, Slot: var made } && (uint)made < (uint)keptCapacity && owners[made] == owner && runs[made] == count ) continue;

			var start = TakeRange( count );
			if ( start < 0 )
			{
				// The free range at the end, if any, grows to fit it
				var tail = freeRanges.Count > 0 && freeRanges[^1] is var last && last.Start + last.Length == keptCapacity ? last.Length : 0;
				var from = keptCapacity;
				GrowKept( count - tail, keepFirst: int.MaxValue );
				GiveRange( from, keptCapacity - from );
				start = TakeRange( count );
			}

			if ( (uint)index >= (uint)keptByIndex.Length ) Array.Resize( ref keptByIndex, Math.Max( index + 1, keptByIndex.Length * 2 ) );
			for ( int i = 0; i < count; i++ )
			{
				owners[start + i] = owner;
				runs[start + i] = i == 0 ? count : -1;
				kept[start + i].VertexCacheOffset = (uint)frame;
			}

			used[start] = frame;
			keptByIndex[index] = (start, int.MinValue);
		}

		wantedRuns.Clear();
	}

	static int RunLength( RenderObject owner ) => owner switch
	{
		AggregateObject aggregate => aggregate.Fragments.Length,
		InstancedMeshObject instances => instances.RunLength,
		MeshObject { Mesh: { HasDrawTints: true } mesh } => mesh.TintEntryCount,
		_ => 0,
	};

	/// <summary>The first slot of the smallest free range <paramref name="count"/> slots fit in, taken from it; -1 when none does.</summary>
	int TakeRange( int count )
	{
		var best = -1;
		for ( int i = 0; i < freeRanges.Count; i++ )
		{
			var length = freeRanges[i].Length;
			if ( length >= count && (best < 0 || length < freeRanges[best].Length) )
			{
				best = i;
				if ( length == count ) break;
			}
		}

		if ( best < 0 ) return -1;
		var (start, have) = freeRanges[best];
		if ( have == count ) freeRanges.RemoveAt( best );
		else freeRanges[best] = (start + count, have - count);
		return start;
	}

	/// <summary>Make slots [<paramref name="start"/>, +<paramref name="length"/>) free for runs, merged with free neighbours.</summary>
	void GiveRange( int start, int length )
	{
		if ( length <= 0 ) return;

		// The first range after it
		int lo = 0, hi = freeRanges.Count;
		while ( lo < hi )
		{
			var mid = (lo + hi) >> 1;
			if ( freeRanges[mid].Start < start ) lo = mid + 1;
			else hi = mid;
		}

		var end = start + length;
		if ( lo < freeRanges.Count && freeRanges[lo].Start == end )
		{
			end += freeRanges[lo].Length;
			freeRanges.RemoveAt( lo );
		}

		if ( lo > 0 && freeRanges[lo - 1] is var before && before.Start + before.Length == start )
		{
			freeRanges[lo - 1] = (before.Start, end - before.Start);
			return;
		}

		freeRanges.Insert( lo, (start, end - start) );
	}

	/// <summary>Give back the run starting at <paramref name="slot"/>: its slots are no one's, free for another run.</summary>
	void ReleaseRun( int slot )
	{
		UnpinResidentSlot( slot );
		var length = runs[slot];
		for ( int i = 0; i < length; i++ )
		{
			owners[slot + i] = null;
			runs[slot + i] = 0;
		}

		GiveRange( slot, length );
	}

	/// <summary>
	/// Make <paramref name="count"/> or more kept slots, between frames. The kept entries grow by half at least, so growing
	/// slot by slot doesn't copy them every frame.
	/// </summary>
	void GrowKept( int count, int keepFirst = 0 )
	{
		var capacity = keptCapacity + Math.Max( count, Math.Max( keptCapacity / 2, 64 ) );
		Array.Resize( ref kept, capacity );
		Array.Resize( ref owners, capacity );
		Array.Resize( ref used, capacity );
		Array.Resize( ref runs, capacity );
		Array.Resize( ref free, capacity );
		Array.Resize( ref dirtyFrames, capacity );

		// Lowest first, but for the first keepFirst new slots, which runs take
		for ( int slot = capacity - 1; slot >= keptCapacity + (long)keepFirst; slot-- )
			free[freeCount++] = slot;

		keptCapacity = capacity;
	}

	/// <summary>
	/// Give back the kept slots of objects not drawn for <see cref="SlotLifetime"/> frames: removed, or out of view.
	/// </summary>
	void Sweep()
	{
		var live = 0;
		for ( int slot = 0; slot < keptCapacity; slot++ )
		{
			// A run's later slots go with its first, and it's kept whole for another run as long
			if ( runs[slot] < 0 || owners[slot] is null ) continue;
			if ( frame - used[slot] < SlotLifetime || ResidentSlotPinned( slot, frame - 1 ) )
			{
				live += Math.Max( runs[slot], 1 );
				continue;
			}

			if ( runs[slot] > 0 )
			{
				var length = runs[slot];
				ReleaseRun( slot );
				slot += length - 1;
				continue;
			}

			owners[slot] = null;
			UnpinResidentSlot( slot );
			free[freeCount++] = slot;
		}
		if ( live == 0 && keptCapacity != 0 ) ResetKept();
		else if ( keptCapacity - live >= 1024 && (long)live * 4 <= keptCapacity ) CompactKept( live );

		for ( int i = 0; i < skins.Length; i++ )
			if ( skins[i].Owner is not null && frame - skins[i].Frame >= SlotLifetime ) skins[i] = default;
	}

	/// <summary>Changes when persistent IDs must be rebuilt before a resident list can be reused.</summary>
	internal int KeptLayoutVersion { get; private set; }

	// Keep live runs contiguous, retaining their current entries but not the GPU motion history at the old indices.
	void CompactKept( int live )
	{
		var capacity = live + Math.Max( live / 2, 64 );
		var newKept = new Entry[capacity];
		var newOwners = new RenderObject[capacity];
		var newUsed = new int[capacity];
		var newRuns = new int[capacity];
		var newLookup = new (int Slot, int Version)[Math.Min( keptByIndex.Length, World?.Count ?? keptByIndex.Length )];
		Array.Fill( newLookup, (-1, 0) );
		var next = 0;
		for ( int old = 0; old < keptCapacity; old++ )
		{
			if ( owners[old] is not { } owner ) continue;
			var length = Math.Max( runs[old], 1 );
			Array.Copy( kept, old, newKept, next, length );
			Array.Copy( owners, old, newOwners, next, length );
			Array.Copy( runs, old, newRuns, next, length );
			newUsed[next] = used[old];
			var index = IndexOf( owner );
			if ( (uint)index < (uint)newLookup.Length && keptByIndex[index].Slot == old )
				newLookup[index] = (next, keptByIndex[index].Version);
			next += length;
			old += length - 1;
		}

		(kept, owners, used, runs, keptByIndex) = (newKept, newOwners, newUsed, newRuns, newLookup);
		keptCapacity = capacity;
		free = new int[capacity];
		freeCount = 0;
		for ( int slot = capacity - 1; slot >= live; --slot ) free[freeCount++] = slot;
		freeRanges.Clear();
		freeRanges.TrimExcess();
		dirtyFrames = new int[capacity];
		dirtyScratch = [];
		InvalidateKeptLayout();
	}

	void ResetKept()
	{
		kept = [];
		owners = [];
		used = runs = free = dirtyFrames = dirtyScratch = [];
		keptByIndex = [];
		InvalidateKeptLayout();
		keptCapacity = freeCount = wanted = 0;
		wantedRuns.Clear();
		freeRanges.Clear();
		freeRanges.TrimExcess();
	}

	void InvalidateKeptLayout()
	{
		KeptLayoutVersion++;
		residentPins = null;
		residentPinFrame = 0;
		if ( dirty is not null )
		{
			foreach ( var slots in dirty )
			{
				slots.Clear();
				slots.TrimExcess();
			}
			Array.Clear( bufferFrames );
			DisposeBuffers();
		}
	}

	/// <summary>
	/// Each object's frame entry this frame, by its world index, and the <see cref="Generation"/> it was written in. Kept
	/// here rather than on the objects: writing an object while workers read it to cull shadow views makes the cores fight
	/// over its memory.
	/// </summary>
	(int Generation, int Slot)[] objectSlots = [];

	/// <summary>
	/// An object's index in <see cref="World"/>, or its own world's when there's none or that doesn't hold it.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	int IndexOf( RenderObject obj )
	{
		if ( World is null || ReferenceEquals( obj.World, World ) ) return obj.Index;
		var index = obj.IndexIn( World );
		return index >= 0 ? index : obj.Index;
	}

	/// <summary>
	/// An object's frame entry this frame: written the first time a view asks for it, the same slot after that.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public int SlotFor( RenderObject obj, in Matrix m, Color tint )
	{
		ref var entry = ref ObjectSlot( obj );
		if ( entry.Generation == Generation ) return entry.Slot;

		entry = (Generation, Add( m, tint ));
		return entry.Slot;
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	ref (int Generation, int Slot) ObjectSlot( RenderObject obj )
	{
		var index = IndexOf( obj );
		if ( (uint)index >= (uint)objectSlots.Length ) Array.Resize( ref objectSlots, Math.Max( index + 1, objectSlots.Length * 2 ) );
		return ref objectSlots[index];
	}

	/// <summary>
	/// The entry an object was given this frame, kept or not, or -1 - for the tests.
	/// </summary>
	internal int SlotOf( RenderObject obj )
	{
		var index = IndexOf( obj );
		if ( (uint)index < (uint)keptByIndex.Length && keptByIndex[index].Slot is var slot && (uint)slot < (uint)keptCapacity && owners[slot] == obj
			&& (used[slot] == frame || ResidentSlotPinned( slot, frame )) )
			return slot;

		return (uint)index < (uint)objectSlots.Length && objectSlots[index].Generation == Generation ? objectSlots[index].Slot : -1;
	}

	/// <summary>
	/// Write or reuse rigid per-draw entries across all LODs, combining object and draw tints
	/// (<c>CBaseSceneObjectDesc</c>). Returns the first slot.
	/// </summary>
	public int TintedSlotsFor( RenderObject obj, in Matrix m, Color tint, RenderMesh mesh )
	{
		ref var slot = ref ObjectSlot( obj );
		if ( slot.Generation == Generation ) return slot.Slot;

		slot = (Generation, FrameBase + Count);
		for ( int lod = 0; lod < mesh.LodCount; lod++ )
		{
			foreach ( var draw in mesh.DrawsForLod( lod ) )
			{
				var drawTint = draw.Tint ?? Vector3.One;
				Add( m, new Color( tint.r * drawTint.x, tint.g * drawTint.y, tint.b * drawTint.z, tint.a ) );
			}
		}

		return slot.Slot;
	}

	/// <summary>Where the aggregate's fragment instance IDs start this frame, or -1 when none were written.</summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal int AggregateFirstInstance( int index )
	{
		if ( (uint)index < (uint)residentAggregateInstances.Length && residentAggregateVersion != 0 )
		{
			ref readonly var resident = ref residentAggregateInstances[index];
			if ( resident.Version == residentAggregateVersion ) return resident.FirstInstancePlusOne - 1;
		}
		if ( (uint)index >= (uint)aggregateInstances.Length ) return -1;
		ref readonly var run = ref aggregateInstances[index];
		return run.Generation == Generation ? run.FirstInstancePlusOne - 1 : -1;
	}

	internal void SetAggregateFirstInstance( int index, int firstInstance, bool resident )
	{
		ref var table = ref (resident ? ref residentAggregateInstances : ref aggregateInstances);
		if ( index >= table.Length ) Array.Resize( ref table, Math.Max( index + 1, table.Length * 2 ) );
		table[index] = (Generation, firstInstance + 1);
	}

	internal void BeginResidentAggregates() => residentAggregateVersion = Generation;

	/// <summary>At this offset the preceding frame's IDs have not been overwritten. Publish the same range and lookup version.</summary>
	internal void ReuseResidentInstances( int count, int version )
	{
		var first = InstanceCount;
		InstanceCount += count;
		residentAggregateVersion = version;
		if ( first == 0 ) KeepInstancePrefix( version );
	}

	internal void KeepInstancePrefix( int version )
	{
		idPrefixLength = InstanceCount;
		idPrefixVersion = version;
	}

	/// <summary>
	/// Append a transform slot to the instance-ID stream and return its index.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public int AddInstance( int slot )
	{
		if ( InstanceCount == ids.Length ) Array.Resize( ref ids, ids.Length * 2 );

		ids[InstanceCount] = (uint)slot;
		return InstanceCount++;
	}

	/// <summary>
	/// This buffer's frames so far: one more each <see cref="Clear"/>.
	/// </summary>
	public int Frame => frame;

	/// <summary>
	/// Append instance ids, returning the first one's index.
	/// </summary>
	public int AddInstances( ReadOnlySpan<uint> slots )
	{
		if ( InstanceCount + slots.Length > ids.Length ) Array.Resize( ref ids, Math.Max( InstanceCount + slots.Length, ids.Length * 2 ) );

		var first = InstanceCount;
		slots.CopyTo( ids.AsSpan( first ) );
		InstanceCount += slots.Length;
		return first;
	}

	/// <summary>
	/// The instance ids written this frame from <paramref name="first"/> on.
	/// </summary>
	public ReadOnlySpan<uint> InstancesFrom( int first ) => ids.AsSpan( first, InstanceCount - first );

	/// <summary>
	/// Count a kept slot, or a run by its first slot, as drawn this frame, as <see cref="KeptSlotFor"/> does for a current one.
	/// </summary>
	public void KeepUsed( int slot )
	{
		if ( (uint)slot < (uint)keptCapacity ) used[slot] = frame;
	}

	BitArray residentPins;
	int residentPinFrame;

	internal void ResetResidentPins()
	{
		residentPins?.SetAll( false );
		residentPinFrame = 0;
	}

	internal void PinResidentSlot( int slot )
	{
		residentPins ??= new BitArray( keptCapacity );
		if ( residentPins.Length < keptCapacity ) residentPins.Length = keptCapacity;
		residentPins.Set( slot, true );
	}

	internal void UnpinResidentSlot( int slot )
	{
		if ( residentPins is not null && (uint)slot < (uint)residentPins.Length ) residentPins.Set( slot, false );
	}

	internal void RenewResidentPins() => residentPinFrame = frame;

	bool ResidentSlotPinned( int slot, int expectedFrame )
		=> residentPinFrame == expectedFrame && residentPins is not null && slot < residentPins.Length && residentPins[slot]
			&& (World is null || owners[slot].IndexIn( World ) >= 0);

	/// <summary>
	/// Write a frame entry: a transform and tint, returning its slot.
	/// </summary>
	public int Add( in Matrix m, Color tint )
	{
		if ( Count == entries.Length ) Array.Resize( ref entries, entries.Length * 2 );

		// Most objects share a tint: pack it once
		if ( tint.r != packedTint.r || tint.g != packedTint.g || tint.b != packedTint.b )
		{
			packedTint = tint;
			packedRgb = PackRgb888( tint );
		}

		ref var entry = ref entries[Count];
		entry = MakeEntry( m, packedRgb );
		entry.Alpha = tint.a;
		return FrameBase + Count++;
	}

	Color packedTint = Color.White;
	uint packedRgb = PackRgb888( Color.White );

	/// <summary>
	/// Write a frame entry from a transform already in native's row layout (<c>matrix3x4_t</c>) and a tint, returning its slot.
	/// </summary>
	public int Add( in Matrix3x4 m, Color tint )
	{
		if ( Count == entries.Length ) Array.Resize( ref entries, entries.Length * 2 );

		entries[Count] = new Entry { Row0 = m.Row0, Row1 = m.Row1, Row2 = m.Row2, Alpha = tint.a, TintRgb888 = PackRgb888( tint ) };
		return FrameBase + Count++;
	}

	/// <summary>
	/// A rigid object's entry: its matrix and tint, with no skinning.
	/// </summary>
	internal static Entry MakeEntry( in Matrix m, Color tint )
	{
		var entry = MakeEntry( m, PackRgb888( tint ) );
		entry.Alpha = tint.a;
		return entry;
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static Entry MakeEntry( in Matrix m, uint tintRgb888 )
	{
		// Transpose into native column-vector layout.
		return new Entry
		{
			Row0 = new( m.M11, m.M21, m.M31, m.M41 ),
			Row1 = new( m.M12, m.M22, m.M32, m.M42 ),
			Row2 = new( m.M13, m.M23, m.M33, m.M43 ),
			TintRgb888 = tintRgb888,
		};
	}

	/// <summary>A skinned object's base slots plus 1 by model mesh, each with the frame it was written, and the last of those.</summary>
	record struct Skin( MeshObject Owner, RenderMesh Mesh, int Frame, (int Frame, int Slot)[] Meshes );

	/// <summary>Skinned objects' base slots, by world index.</summary>
	Skin[] skins = [];

	/// <summary>
	/// Whether skinned base entries name their mesh's base slot last frame, for object motion (<see cref="RenderView.ObjectMotion"/>):
	/// off, they name none and nothing is tracked, so a frame that starts reading motion gets its skinned meshes' from the next.
	/// </summary>
	public bool TracksSkins { get; set; }

	// The packed frame layout still starts each pose with a per-frame base and morph entry. Retain unchanged bones in
	// place only when the same mesh occupied the exact same CPU range last frame and the target ring slot saw that range.
	readonly record struct SkinRange( MeshObject Owner, RenderMesh Model, RenderMesh.MeshSkin Skin, int Local, int Pose, int Transform, int Since, int FirstSince );
	List<SkinRange> skinRanges = new(), previousSkinRanges = new();
	int previousSkinRange;
	int[] bufferFrameBases;
	readonly List<(int Start, int Count)> frameUploadRanges = new();

	internal bool TryReuseSkinned( MeshObject owner, int mesh, RenderMesh.MeshSkin skin, Color tint, out int slot )
	{
		slot = -1;
		while ( previousSkinRange < previousSkinRanges.Count && previousSkinRanges[previousSkinRange].Local < Count ) previousSkinRange++;
		if ( previousSkinRange >= previousSkinRanges.Count ) return false;
		var previous = previousSkinRanges[previousSkinRange];
		if ( previous.Local != Count || !ReferenceEquals( previous.Owner, owner ) || !ReferenceEquals( previous.Skin, skin )
			|| !ReferenceEquals( previous.Model, owner.Mesh ) || previous.Pose != owner.BonePoseVersion || previous.Transform != owner.TransformVersion ) return false;

		ref readonly var firstBone = ref entries[Count + 2];
		var firstSince = firstBone.TintRgb888 == PackRgb888( tint ) && BitConverter.SingleToInt32Bits( firstBone.Alpha ) == BitConverter.SingleToInt32Bits( tint.a )
			? previous.FirstSince : frame;
		slot = AppendSkinned( owner, mesh, tint, skin.BlendWeightCount, default, skin.BoneCount );
		skinRanges.Add( previous with { FirstSince = firstSince } );
		return true;
	}

	internal int AddSkinPose( MeshObject owner, int mesh, RenderMesh.MeshSkin skin, Color tint, ReadOnlySpan<Matrix3x4> bones )
	{
		skinRanges.Add( new SkinRange( owner, owner.Mesh, skin, Count, owner.BonePoseVersion, owner.TransformVersion, frame, frame ) );
		return AppendSkinned( owner, mesh, tint, skin.BlendWeightCount, bones, bones.Length );
	}

	/// <summary>
	/// Append base, morph and bone frame entries for <paramref name="owner"/>'s model mesh <paramref name="mesh"/>; return the
	/// base slot (<c>CAnimatableSceneObjectDesc::AllocateTransforms</c>, <c>SetupBones</c>). Vertex-cache offset is assigned later.
	/// </summary>
	public int AddSkinned( MeshObject owner, int mesh, Color tint, int blendWeights, ReadOnlySpan<Matrix3x4> bones )
		=> AppendSkinned( owner, mesh, tint, blendWeights, bones, bones.Length );

	int AppendSkinned( MeshObject owner, int mesh, Color tint, int blendWeights, ReadOnlySpan<Matrix3x4> bones, int boneCount )
	{
		var count = 2 + boneCount;
		while ( Count + count > entries.Length ) Array.Resize( ref entries, entries.Length * 2 );

		var local = Count;
		ref var first = ref entries[local];
		first = default;

		// Match native's base-entry animation fields; Row2.w, which no shader reads, is the mesh's base slot last frame plus 1
		first.Row0 = new( 0, 0, 1, 1 );
		first.Row2.w = TracksSkins ? LastSkinSlot( owner, mesh, FrameBase + local ) : 0;
		first.Alpha = tint.a;
		first.TintRgb888 = PackRgb888( tint );
		first.VertexCacheOffset = uint.MaxValue;
		first.BlendWeightCount = (uint)blendWeights;

		entries[local + 1] = default;

		for ( int i = 0; i < bones.Length; i++ )
		{
			ref var bone = ref entries[local + 2 + i];
			bone = default;
			bone.Row0 = bones[i].Row0;
			bone.Row1 = bones[i].Row1;
			bone.Row2 = bones[i].Row2;
		}

		// SetupBones copies the extra data into the first bone too
		if ( boneCount > 0 )
		{
			ref var bone = ref entries[local + 2];
			bone.Alpha = first.Alpha;
			bone.TintRgb888 = first.TintRgb888;
			bone.VertexCacheOffset = first.VertexCacheOffset;
			bone.BlendWeightCount = first.BlendWeightCount;
		}

		Count += count;
		return FrameBase + local;
	}

	// The world boxes of skinned meshes' objects, by the frame slot each of their meshes reads, with the generation that kept
	// them (SetSkinBounds)
	(Vector3 Center, Vector3 Extents, int Generation)[] skinBounds = new (Vector3, Vector3, int)[256];

	/// <summary>
	/// Keep the world box of the object whose skinned mesh's instances read frame slot <paramref name="slot"/>. A skinned
	/// draw's instances are base entries (<see cref="AddSkinned"/>), which hold no transform to place a box by, so a receiver
	/// mask tests them by this (<see cref="TrySkinBounds"/>).
	/// </summary>
	internal void SetSkinBounds( int slot, Vector3 center, Vector3 extents )
	{
		var local = slot - FrameBase;
		if ( local >= skinBounds.Length ) Array.Resize( ref skinBounds, Math.Max( local + 1, entries.Length ) );
		skinBounds[local] = (center, extents, Generation);
	}

	/// <summary>
	/// The world box kept this frame for frame slot <paramref name="slot"/> (<see cref="SetSkinBounds"/>); false for a slot
	/// none was kept for (an object another buffer's prepare reset the slots of meanwhile), which a mask must keep.
	/// </summary>
	internal bool TrySkinBounds( int slot, out Vector3 center, out Vector3 extents )
	{
		var local = slot - FrameBase;
		if ( (uint)local < (uint)skinBounds.Length && skinBounds[local].Generation == Generation )
		{
			(center, extents, _) = skinBounds[local];
			return true;
		}

		(center, extents) = (default, default);
		return false;
	}

	/// <summary>
	/// A rigid mesh that can morph (no skeleton): its object's entry, as <see cref="Add(in Matrix, Color)"/> writes it and as
	/// skinning with no weights reads it, then its morph entry (<see cref="SetMorphSubrect"/>), as native keeps a rigid
	/// object's after its transform. Returns the object's slot.
	/// </summary>
	public int AddMorphable( in Matrix m, Color tint )
	{
		var slot = Add( m, tint );
		if ( Count == entries.Length ) Array.Resize( ref entries, entries.Length * 2 );
		entries[Count++] = default;
		return slot;
	}

	/// <summary>Note <paramref name="slot"/> as the owner's mesh's base slot this frame; its base slot last frame plus 1, or 0.</summary>
	int LastSkinSlot( MeshObject owner, int mesh, int slot )
	{
		var index = IndexOf( owner );
		if ( (uint)index >= (uint)skins.Length ) Array.Resize( ref skins, Math.Max( index + 1, skins.Length * 2 ) );

		ref var skin = ref skins[index];
		if ( skin.Owner != owner || skin.Mesh != owner.Mesh ) skin = new( owner, owner.Mesh, frame, new (int, int)[owner.Mesh.ModelMeshCount] );
		ref var last = ref skin.Meshes[mesh];
		var previous = last.Frame == frame - 1 ? last.Slot : 0;
		(last, skin.Frame) = ((frame, slot + 1), frame);
		return previous;
	}

	/// <summary>
	/// Store atlas U/V offsets and ranges in the morph entry (<c>CalculateMorphSubrectData</c>).
	/// </summary>
	public void SetMorphSubrect( int baseSlot, Vector4 subrect )
	{
		ref var entry = ref entries[baseSlot - FrameBase + 1];
		entry.Row0.z = subrect.x;
		entry.Row0.w = subrect.y;
		entry.Row1.w = subrect.z;
		entry.Row2.w = subrect.w;
	}

	/// <summary>
	/// Assign a skinned entry's vertex-cache block before upload.
	/// </summary>
	public void SetVertexCacheOffset( int slot, int offset ) => entries[slot - FrameBase].VertexCacheOffset = (uint)offset;

	/// <summary>
	/// An entry as written - for the tests.
	/// </summary>
	internal Entry this[int slot] => slot < keptCapacity ? kept[slot] : entries[slot - FrameBase];

	/// <summary>
	/// The entry an instance reads - for the tests.
	/// </summary>
	internal int InstanceSlot( int instance ) => (int)ids[instance];

	int[] dirtyScratch = [];

	/// <summary>
	/// Kept slots uploaded in the last <see cref="Upload"/>, for the tests: all of them for a buffer that's new or missed frames,
	/// else the ones written since it was last current.
	/// </summary>
	internal int KeptUploaded { get; private set; }

	/// <summary>
	/// Copy this frame's entries and instance ids to the GPU: into the next of the buffers frames in flight read, the kept
	/// entries written since it was last current, coalesced into ranges, then the frame entries after them.
	/// </summary>
	public void Upload( GpuContext context )
	{
		Previous = bufferFrames[ring] == frame - 1 ? Current : null;
		ring = (ring + 1) % buffers.Length;
		uploadPending = true;
		ref var buffer = ref buffers[ring];

		var needed = keptCapacity + Count;
		var full = false;
		if ( buffer is null || buffer.ElementCount < needed )
		{
			// The device keeps a buffer in-flight frames use until they're done
			var size = Math.Max( Math.Max( needed, 256 ), (buffer?.ElementCount ?? 0) * 2 );
			buffer?.Dispose();
			buffer = new GpuBuffer<Entry>( size, GpuBuffer.UsageFlags.Structured, "Borealis transforms" );
			full = true;
		}

		// The writes of the frames since it was last current are all it lacks, if they're still known
		var since = bufferFrames[ring];
		full |= since == 0 || frame - since > buffers.Length;
		bufferFrames[ring] = frame;

		KeptUploaded = 0;
		if ( keptCapacity > 0 )
		{
			if ( full ) UploadKept( context, buffer, 0, keptCapacity );
			else UploadDirty( context, buffer, since );
		}

		UploadFrameEntries( context, buffer, !full && bufferFrameBases[ring] == keptCapacity ? since : 0 );
		bufferFrameBases[ring] = keptCapacity;
		Current = buffer;

		var instanceIds = ids.AsSpan( 0, InstanceCount );
		if ( idPrefixLength > 0 ) idRing.UploadWithPrefix( context, instanceIds, idPrefixLength, idPrefixVersion, out _, ids.Length );
		else idRing.Upload( context, instanceIds, ids.Length );
	}

	void UploadFrameEntries( GpuContext context, GpuBuffer<Entry> buffer, int since )
	{
		if ( Count == 0 ) return;
		if ( since == 0 || skinRanges.Count == 0 )
		{
			context.UploadBuffer( buffer, entries.AsSpan( 0, Count ), keptCapacity * EntrySize );
			return;
		}

		frameUploadRanges.Clear();
		var start = 0;
		foreach ( ref readonly var range in CollectionsMarshal.AsSpan( skinRanges ) )
		{
			if ( since < range.Since ) continue;
			var skip = range.Local + (since >= range.FirstSince ? 2 : 3);
			var end = range.Local + 2 + range.Skin.BoneCount;
			if ( skip >= end ) continue;
			if ( skip > start ) frameUploadRanges.Add( (start, skip - start) );
			start = end;
		}
		if ( start == 0 )
		{
			context.UploadBuffer( buffer, entries.AsSpan( 0, Count ), keptCapacity * EntrySize );
			return;
		}
		if ( start < Count ) frameUploadRanges.Add( (start, Count - start) );
		context.UploadBufferRegions<Entry>( buffer, entries.AsSpan( 0, Count ), CollectionsMarshal.AsSpan( frameUploadRanges ), keptCapacity );
	}

	/// <summary>Forget the last slot's recorded writes if setup did not submit them.</summary>
	internal void EndUpload( bool submitted )
	{
		if ( uploadPending && !submitted )
		{
			bufferFrames[ring] = 0;
			Current = Previous = null;
		}
		uploadPending = false;
		idRing.EndUpload( submitted );
	}

	void UploadKept( GpuContext context, GpuBuffer<Entry> buffer, int start, int count )
	{
		context.UploadBuffer( buffer, kept.AsSpan( start, count ), start * EntrySize );
		KeptUploaded += count;
	}

	/// <summary>
	/// The kept slots written in the frames a buffer missed, sorted, in runs: slots a few apart go up as one copy.
	/// </summary>
	void UploadDirty( GpuContext context, GpuBuffer<Entry> buffer, int since )
	{
		var total = 0;
		for ( int at = since + 1; at <= frame; at++ ) total += dirty[at % dirty.Length].Count;
		if ( total == 0 ) return;

		var capacity = Math.Min( total, keptCapacity );
		if ( dirtyScratch.Length < capacity ) dirtyScratch = new int[Math.Max( capacity, dirtyScratch.Length * 2 )];
		var count = 0;
		for ( int at = since + 1; at <= frame; at++ )
		{
			foreach ( var slot in dirty[at % dirty.Length] )
				if ( dirtyFrames[slot] == at ) dirtyScratch[count++] = slot;
		}
		if ( count == 0 ) return;
		if ( count > keptCapacity / 4 )
		{
			UploadKept( context, buffer, 0, keptCapacity );
			return;
		}

		var slots = dirtyScratch.AsSpan( 0, count );
		slots.Sort();
		const int Gap = 8;
		var first = slots[0];
		var last = first;
		for ( int i = 1; i < slots.Length; i++ )
		{
			if ( slots[i] - last <= Gap )
			{
				last = slots[i];
				continue;
			}

			UploadKept( context, buffer, first, last - first + 1 );
			first = last = slots[i];
		}

		UploadKept( context, buffer, first, last - first + 1 );
	}

	/// <summary>
	/// Pack RGB with red in bits 16–23; clamp and round ties to even (<c>CreateExtraShaderData_TintRGBA32</c>, <c>RoundFloatToByte</c>).
	/// </summary>
	internal static uint PackRgb888( Color color ) => Channel( color.r ) << 16 | Channel( color.g ) << 8 | Channel( color.b );

	static uint Channel( float value ) => (uint)MathF.Round( Math.Clamp( value, 0, 1 ) * 255.0f );

	public void Dispose()
	{
		DisposeBuffers();
		idRing.Dispose();
	}

	void DisposeBuffers()
	{
		if ( buffers is null ) return;
		for ( int i = 0; i < buffers.Length; i++ )
		{
			buffers[i]?.Dispose();
			buffers[i] = null;
		}

		uploadPending = false;
		Current = Previous = null;
	}
}
