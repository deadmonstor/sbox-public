using Borealis.Gpu;

namespace Sandbox.BorealisLab;

/// <summary>Read frame GPU times by submitted frame number, so warm-up never contributes to measured samples.</summary>
internal sealed class FrameGpuTimings : IDisposable
{
	const int Slots = 4;
	readonly Device gpu;
	readonly TimestampQueries queries;
	readonly double period;
	readonly ulong mask;
	readonly long[] pending = [-1, -1, -1, -1];
	long measureFrom = long.MaxValue;
	readonly int stamps;
	readonly Sample onSample;

	internal delegate void Sample( long frame, bool measured, ReadOnlySpan<ulong> ticks );

	public List<double> Samples { get; } = new();
	public bool Supported => queries is not null;

	public FrameGpuTimings( Device gpu, int stamps = 2, Sample onSample = null )
	{
		this.gpu = gpu;
		this.stamps = stamps;
		this.onSample = onSample;
		var bits = gpu.TimestampValidBits( QueueType.Graphics );
		if ( bits == 0 ) return;
		queries = gpu.CreateTimestamps( Slots * stamps );
		period = gpu.Capabilities.TimestampPeriod / 1e6;
		mask = Mask( bits );
	}

	internal static ulong Mask( int bits ) => bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;

	public double Elapsed( ulong begin, ulong end ) => ((end - begin) & mask) * period;

	public void Start( long frame )
	{
		measureFrom = frame;
		Samples.Clear();
	}

	public (TimestampQueries, int)? Begin( long frame )
	{
		if ( queries is null ) return null;
		Read( frame - Slots );
		var slot = (int)(frame % Slots);
		pending[slot] = frame;
		return (queries, slot * stamps);
	}

	public void End( CommandList list, long frame )
	{
		if ( queries is not null ) list.WriteTimestamp( queries, (int)(frame % Slots) * stamps + stamps - 1 );
	}

	public double Read( long frame )
	{
		if ( queries is null || frame < 0 ) return double.NaN;
		var slot = (int)(frame % Slots);
		if ( pending[slot] != frame ) return double.NaN;
		Span<ulong> ticks = stackalloc ulong[stamps];
		if ( !queries.TryRead( slot * stamps, ticks ) ) return double.NaN;
		pending[slot] = -1;
		var ms = Elapsed( ticks[0], ticks[^1] );
		if ( onSample is not null ) onSample( frame, frame >= measureFrom, ticks );
		else if ( frame >= measureFrom ) Samples.Add( ms );
		return ms;
	}

	public void Finish( long nextFrame )
	{
		if ( Supported && nextFrame > measureFrom )
		{
			gpu.WaitIdle();
			for ( var frame = Math.Max( measureFrom, nextFrame - Slots ); frame < nextFrame; frame++ ) Read( frame );
		}
		measureFrom = long.MaxValue;
	}

	public void Dispose() => queries?.Dispose();
}
