using Borealis.Gpu;
using Borealis.Vulkan;
using System.Threading;

namespace Borealis.Backend;

/// <summary>Records timestamps for command lists, passes and caller-defined scopes. Read results with <see cref="TryRead"/> after GPU completion and before the frame slot is reused.</summary>
/// <remarks>
/// A timestamp written while rendering can land where the rendering ends (it does on Nvidia). With <see cref="SplitRendering"/>,
/// passes close rendering at both ends (BackendContext.BeginGpuScope), so theirs stand; the caller's own scopes don't, and take no time
/// they can't bound: one beginning inside rendering starts where it ends, one ending inside rendering it didn't begin in
/// ends where it began. What they can't bound stays in their pass.
/// </remarks>
internal sealed class PassTimer : IDisposable
{
	/// <summary>Frames kept at once.</summary>
	public const int Slots = 4;
	const int PerSlot = 1024;

	// A scope handle: the slot's use (its generation) above the slot and the scope's index in it, so a handle from a use of
	// the slot that's been reset since is refused rather than taken for a scope of the new one. Kept below 2^30: callers add
	// to handles (BackendContext's GpuScope markers)
	const int HandleBits = 12;
	const int GenerationMask = (1 << 18) - 1;

	/// <summary>Timestamp and statistics query indices with recording counters at the start and across the scope. A query of -1 disables statistics.</summary>
	public record struct Scope( string Name, ScopeKind Kind, int Begin, int End, int Query, Recorded Before, Recorded Recorded )
	{
		/// <summary>The list it began in, whose nesting it counts in until it ends.</summary>
		public CommandList List { get; init; }

		/// <summary>Whether it's a GPU counter sample too (<see cref="Device.Counters"/>).</summary>
		public bool Sampled { get; init; }

		/// <summary>Whether it began inside another scope of its list that isn't the list's own (light binning inside setup).</summary>
		public bool Nested { get; init; }

		/// <summary>Whether its list runs on the compute queue.</summary>
		public bool Compute { get; init; }

		/// <summary>Whether it began while its list was rendering.</summary>
		public bool InRendering { get; init; }

		/// <summary>Whether it's the caller's own and ended inside rendering it didn't begin in, so its end is taken as its start.</summary>
		public bool EndUnknown { get; init; }
	}

	/// <summary>Draw calls, pipeline binds, descriptor set binds, rendering scopes and barrier calls recorded.</summary>
	public readonly record struct Recorded( int Draws, int Pipelines, int Sets, int Scopes, int Barriers )
	{
		public static Recorded Of( CommandList list )
		{
			var c = list.Counts;
			return new( c.Draws, c.Pipelines, c.Sets, c.Scopes, c.Barriers );
		}

		public Recorded Since( Recorded before ) => new( Draws - before.Draws, Pipelines - before.Pipelines, Sets - before.Sets, Scopes - before.Scopes, Barriers - before.Barriers );
	}

	/// <summary>What a scope times.</summary>
	public enum ScopeKind { Pass, List, Own }

	/// <summary>A scope's result: its name and kind, when it started and ended (ms from the frame's first timestamp), what the GPU counted and what was recorded.</summary>
	public readonly record struct Timing( string Name, ScopeKind Kind, double Start, double End, PipelineCounts Counts, Recorded Recorded )
	{
		public double Ms => End - Start;

		/// <summary>Whether it ran inside another of its list's scopes (<see cref="Scope.Nested"/>), whose time holds its own.</summary>
		public bool Nested { get; init; }

		/// <summary>Whether its list ran on the compute queue.</summary>
		public bool Compute { get; init; }
	}

	// Track nesting per list because async compute can overlap graphics timestamps.
	readonly Dictionary<CommandList, int> openScopes = new();

	/// <summary>A scope in the GPU's absolute timestamp domain, for joining an external trace.</summary>
	public readonly record struct TickTiming( string Name, ScopeKind Kind, ulong Start, ulong End, int Draws )
	{
		/// <summary>Whether its list ran on the compute queue.</summary>
		public bool Compute { get; init; }
	}

	readonly Device gpu;
	readonly GpuCounters counters;
	// A pool a slot: a pool is in use while any submitted list that wrote any of its queries runs (as validation checks a
	// host reset), so a slot's reset waits only for the lists that wrote its own
	readonly TimestampQueries[] timestamps = new TimestampQueries[Slots];
	readonly PipelineStatistics[] statistics;
	readonly List<Scope>[] scopes = new List<Scope>[Slots];
	// The recordings that wrote each slot's queries, each before it wrote them: the slot is reset once they've all finished
	readonly Dictionary<CommandList, int>[] queryLists = new Dictionary<CommandList, int>[Slots];
	readonly int[] generations = new int[Slots];
	readonly int[] usedTimestamps = new int[Slots];
	readonly int[] usedQueries = new int[Slots];
	readonly long[] frames = new long[Slots];
	readonly long[] began = new long[Slots];
	int slot = -1;
	int resetPending;

	public PassTimer( Device gpu, bool statistics = false )
	{
		this.gpu = gpu;
		counters = gpu.Counters;
		for ( int i = 0; i < Slots; i++ ) timestamps[i] = gpu.CreateTimestamps( PerSlot );
		if ( statistics && gpu.Capabilities.PipelineStatistics )
		{
			this.statistics = new PipelineStatistics[Slots];
			for ( int i = 0; i < Slots; i++ ) this.statistics[i] = gpu.CreatePipelineStatistics( PerSlot / 2 );
		}
		for ( int i = 0; i < Slots; i++ )
		{
			scopes[i] = new();
			queryLists[i] = new( PerSlot );
			frames[i] = -1;
		}
	}

	/// <summary>Whether scopes count pipeline statistics too.</summary>
	public bool Statistics => statistics is not null;

	/// <summary>
	/// Reuse the frame's query slot after GPU completion. If a list using the slot is still unsubmitted, skip timing
	/// this frame and return false. Devices without host query reset use the first recording list to reset the slot.
	/// </summary>
	public bool BeginFrame( long frame )
	{
		var next = (int)(frame % Slots);

		// Held from the check to the reset: a scope can't begin or end in the slot meanwhile, so no list writes its queries
		// unseen. Writers register under it before they record, and only lists already submitted are waited for, so none
		// of them is waiting on this
		lock ( scopes[next] )
		{
			if ( !TryWaitForSlot( next ) || gpu.IsLost )
			{
				SkipFrame();
				return false;
			}

			// Handles of the slot's last use are refused from here
			generations[next] = (generations[next] + 1) & GenerationMask;
			scopes[next].Clear();
			queryLists[next].Clear();
			usedTimestamps[next] = 0;
			usedQueries[next] = 0;
			frames[next] = frame;
			began[next] = System.Diagnostics.Stopwatch.GetTimestamp();
			if ( gpu.Capabilities.HostQueryReset )
			{
				timestamps[next].ResetOnHost( 0, PerSlot );
				statistics?[next].ResetOnHost( 0, PerSlot / 2 );
			}

			// Counter passes advance with the frames that are timed, before the frame's scopes sample them
			counters?.BeginFrame();

			// Before the reset is asked for: the list that takes it resets this slot, not the last frame's
			slot = next;
			if ( !gpu.Capabilities.HostQueryReset ) Volatile.Write( ref resetPending, 1 );
		}

		return true;
	}

	/// <summary>Skip timestamps for this frame. Resolving timestamps can interrupt GPU work on some drivers.</summary>
	public void SkipFrame() => slot = -1;

	/// <summary>Time whole lists only, for GPU busy time without per-pass timestamp overhead.</summary>
	public bool ListsOnly { get; set; }

	/// <summary>
	/// Whether timed passes close rendering at both ends, so each holds only its own work, at the cost of rendering split
	/// at every pass. Off, a pass sharing rendering with the next can take its draws.
	/// </summary>
	public bool SplitRendering { get; set; }

	/// <summary>Number of waits for the GPU before reusing a query slot.</summary>
	public int SlotWaits { get; private set; }

	/// <summary>Wait for the work that actually used the slot, unless some of it is still unsubmitted. Under the slot's lock.</summary>
	bool TryWaitForSlot( int s )
	{
		SyncPoint graphics = default, compute = default;
		foreach ( var (list, version) in queryLists[s] )
		{
			if ( !list.TryGetSubmission( version, out var point ) ) return false;
			if ( point.Queue == QueueType.Compute )
			{
				if ( point.Value > compute.Value ) compute = point;
			}
			else if ( point.Value > graphics.Value ) graphics = point;
		}

		// Reading or waiting on the timeline also lets Vulkan validation retire the query commands.
		var waitGraphics = graphics.IsValid && !gpu.IsComplete( graphics );
		var waitCompute = compute.IsValid && !gpu.IsComplete( compute );
		if ( waitGraphics || waitCompute ) SlotWaits++;
		if ( waitGraphics ) gpu.Wait( graphics );
		if ( waitCompute ) gpu.Wait( compute );
		return true;
	}

	/// <summary>Reset the queries once outside rendering on devices without host query reset.</summary>
	internal void ResetIn( CommandList list )
	{
		var at = slot;
		if ( at < 0 || Interlocked.Exchange( ref resetPending, 0 ) == 0 ) return;
		lock ( scopes[at] ) queryLists[at][list] = list.RecordingVersion;
		list.ResetTimestamps( timestamps[at], 0, PerSlot );
		if ( statistics is not null ) list.ResetQueries( statistics[at], 0, PerSlot / 2 );
	}

	/// <summary>
	/// Start a scope in <paramref name="list"/>; -1 when the frame's run out. With <paramref name="count"/>, statistics
	/// too, which need the list outside rendering or in the scope it ends in, and no other counting scope open in it.
	/// The scope belongs to the frame it began in, even if the next frame begins before it ends.
	/// </summary>
	public int Begin( CommandList list, string name, ScopeKind kind, bool count = true )
	{
		var at = slot;
		if ( at < 0 || ListsOnly && kind != ScopeKind.List ) return -1;

		int begin, index, handle;
		var query = -1;
		var before = Recorded.Of( list );
		lock ( scopes[at] )
		{
			// The slot's reuse began after this frame's: it's not this frame's any more
			if ( slot != at ) return -1;

			ref var used = ref usedTimestamps[at];
			begin = used;
			if ( begin >= PerSlot - 1 ) return -1;
			used = begin + 1;

			// A compute-only queue cannot begin a query for graphics stages.
			if ( statistics is not null && count && kind != ScopeKind.List && list.Queue == QueueType.Graphics )
			{
				query = usedQueries[at]++;
				if ( query >= PerSlot / 2 ) query = -1;
			}

			// Registered before it writes the slot's queries, so a reuse of the slot that follows waits for it
			queryLists[at][list] = list.RecordingVersion;
			index = scopes[at].Count;
			scopes[at].Add( new Scope( name, kind, begin, -1, query, before, default ) { List = list, Compute = list.Queue == QueueType.Compute, InRendering = list.IsRendering } );
			handle = Handle( at, index );
		}

		list.WriteTimestamp( timestamps[at], begin, PipelineStage.AllCommands );
		if ( query >= 0 ) list.BeginQuery( statistics[at], query );

		// GPU counters sample passes and the caller's own scopes, not whole lists, outermost first
		var sampled = counters is not null && kind != ScopeKind.List && counters.BeginScope( list, name );

		var nested = false;
		if ( kind != ScopeKind.List )
		{
			lock ( openScopes )
			{
				var open = openScopes.GetValueOrDefault( list );
				nested = open > 0;
				openScopes[list] = open + 1;
			}
		}

		if ( sampled || nested )
		{
			lock ( scopes[at] )
			{
				if ( TryFind( handle, out _, out _ ) ) scopes[at][index] = scopes[at][index] with { Sampled = sampled, Nested = nested };
			}
		}

		return handle;
	}

	int Handle( int at, int index ) => generations[at] << HandleBits | at * PerSlot + index;

	/// <summary>The slot and index of a scope's handle, if it's still of the slot's current use. Under the slot's lock.</summary>
	bool TryFind( int scope, out int at, out int index )
	{
		var low = scope & ((1 << HandleBits) - 1);
		(at, index) = (low / PerSlot, low % PerSlot);
		return scope >> HandleBits == generations[at] && index < scopes[at].Count;
	}

	static int SlotOf( int scope ) => (scope & ((1 << HandleBits) - 1)) / PerSlot;

	/// <summary>Whether a scope <see cref="Begin"/> started counts statistics.</summary>
	public bool Counts( int scope )
	{
		if ( scope < 0 ) return false;
		lock ( scopes[SlotOf( scope )] ) return TryFind( scope, out var at, out var index ) && scopes[at][index].Query >= 0;
	}

	/// <summary>
	/// End a scope <see cref="Begin"/> started. Usually in the list it began in; it may end in another (the recording that
	/// took over from it), which then writes the end's timestamp, but a statistics query can't span lists, so a counting
	/// scope must end where it began. A scope whose slot has been reused since is dropped.
	/// </summary>
	public void End( CommandList list, int scope )
	{
		if ( scope < 0 ) return;

		var at = SlotOf( scope );
		Scope s;
		int index, end;
		lock ( scopes[at] )
		{
			if ( !TryFind( scope, out _, out index ) ) return;
			s = scopes[at][index];

			// Registered before it writes the slot's queries, as Begin's list is
			queryLists[at][list] = list.RecordingVersion;

			// A statistics query must end even when the timestamp pool is full.
			end = usedTimestamps[at]++;
		}

		if ( s.Sampled ) counters.EndScope( list );
		if ( s.Kind != ScopeKind.List )
		{
			// Its nesting is counted in the list it began in
			var owner = s.List ?? list;
			lock ( openScopes )
			{
				var open = openScopes.GetValueOrDefault( owner ) - 1;
				if ( open > 0 ) openScopes[owner] = open;
				else openScopes.Remove( owner );
			}
		}

		if ( s.Query >= 0 ) list.EndQuery( statistics[at], s.Query );
		if ( end >= PerSlot ) return;

		list.WriteTimestamp( timestamps[at], end, PipelineStage.AllCommands );
		var recorded = Recorded.Of( list ).Since( s.Before );
		var endUnknown = s.Kind == ScopeKind.Own && list.IsRendering && (!s.InRendering || recorded.Scopes > 0);
		lock ( scopes[at] )
		{
			if ( TryFind( scope, out _, out _ ) ) scopes[at][index] = s with { End = end, Recorded = recorded, EndUnknown = endUnknown };
		}
	}

	readonly ulong[] readTicks = new ulong[PerSlot];
	readonly List<Scope> readScopes = new( 64 );
	PipelineCounts[] readCounts = [];

	/// <summary>
	/// Read results in GPU start order, or return false if the frame is unfinished or the slot has been reused.
	/// One reader at a time. Optional absolute ticks are returned in recording order.
	/// </summary>
	public bool TryRead( long frame, List<Timing> into, List<TickTiming> absolute = null )
	{
		into.Clear();
		absolute?.Clear();
		var s = (int)(frame % Slots);
		if ( frames[s] != frame ) return false;

		readScopes.Clear();
		lock ( scopes[s] ) readScopes.AddRange( scopes[s] );
		var used = Math.Min( usedTimestamps[s], PerSlot );
		if ( used == 0 ) return true;

		var ticks = readTicks.AsSpan( 0, used );
		if ( !timestamps[s].TryRead( 0, ticks ) ) return false;

		var queries = Math.Min( usedQueries[s], PerSlot / 2 );
		if ( readCounts.Length < queries ) readCounts = new PipelineCounts[PerSlot / 2];
		var counts = readCounts.AsSpan( 0, queries );
		if ( statistics is not null && !statistics[s].TryRead( 0, counts ) ) return false;

		// The earliest begin, compared across a wrap of the timestamp's valid bits
		ulong? origin = null;
		foreach ( var scope in readScopes )
		{
			if ( scope.End >= 0 && scope.Begin < used && (origin is not { } o || gpu.TicksBetween( o, ticks[scope.Begin] ) < 0) ) origin = ticks[scope.Begin];
		}

		var period = gpu.Capabilities.TimestampPeriod / 1e6;
		foreach ( var scope in readScopes )
		{
			if ( scope.End < 0 || scope.End >= used ) continue;
			var c = scope.Query >= 0 && scope.Query < counts.Length ? counts[scope.Query] : default;
			var end = ticks[scope.EndUnknown ? scope.Begin : scope.End];
			into.Add( new Timing( scope.Name, scope.Kind, gpu.TicksBetween( origin.Value, ticks[scope.Begin] ) * period, gpu.TicksBetween( origin.Value, end ) * period, c, scope.Recorded ) { Nested = scope.Nested, Compute = scope.Compute } );
			absolute?.Add( new TickTiming( scope.Name, scope.Kind, ticks[scope.Begin], end, scope.Recorded.Draws ) { Compute = scope.Compute } );
		}

		into.Sort( ( a, b ) => a.Start.CompareTo( b.Start ) );
		return true;
	}

	/// <summary>When <see cref="BeginFrame"/> began <paramref name="frame"/>, in <see cref="System.Diagnostics.Stopwatch"/> ticks; 0 if its slot has been reused.</summary>
	public long BeganTicks( long frame )
	{
		var s = (int)(frame % Slots);
		return frames[s] == frame ? began[s] : 0;
	}

	public void Dispose()
	{
		foreach ( var pool in timestamps ) pool.Dispose();
		if ( statistics is not null )
		{
			foreach ( var pool in statistics ) pool.Dispose();
		}
	}
}
