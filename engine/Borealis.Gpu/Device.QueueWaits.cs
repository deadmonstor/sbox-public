using System.Diagnostics;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// What a thread waited on the CPU for the GPU for, besides a frame waiting for its slot (<see cref="Device.FrameSlotWaitTicks"/>):
/// time that isn't spent making or uploading anything, kept apart from the upload budgets' time.
/// </summary>
public enum QueueWaitReason
{
	/// <summary>Streamed and moved textures' new images swapped in (<see cref="Device.Replace"/>): both queues drained first.</summary>
	Replacement,

	/// <summary>A memory block's resources moved (<see cref="Device.RelocateDraining"/>): both queues drained, then the copy waited for.</summary>
	Relocation,

	/// <summary>A copy outside a <see cref="Device.DeferUploads"/> scope, submitted and waited for (<see cref="Device.WriteBuffer"/> and friends).</summary>
	Upload,

	/// <summary>A caller's own <see cref="Device.Wait(SyncPoint)"/>: readbacks, tests, tools.</summary>
	Caller,

	/// <summary>A swap chain's optional CPU wait before presentation (<see cref="SwapChain.WaitsForDrawing"/>).</summary>
	Present,

	/// <summary>Everything earlier waited for at once: <see cref="Device.WaitForEarlierFrames"/> (a growing cache), <see cref="Device.WaitIdle"/>.</summary>
	Drain,
}

public sealed partial class Device
{
	const int QueueWaitReasons = 6;
	readonly long[] queueWaitTicks = new long[QueueWaitReasons];
	readonly long[] queueWaitCounts = new long[QueueWaitReasons];

	/// <summary>
	/// <see cref="Stopwatch"/> ticks threads have spent waiting for the GPU for <paramref name="reason"/>, added up. Take the
	/// difference over a run of frames.
	/// </summary>
	public long QueueWaitTicksFor( QueueWaitReason reason ) => Interlocked.Read( ref queueWaitTicks[(int)reason] );

	/// <summary>Waits for <paramref name="reason"/> that found the GPU not there yet, so far: one for each queue that blocked.</summary>
	public long QueueWaitsFor( QueueWaitReason reason ) => Interlocked.Read( ref queueWaitCounts[(int)reason] );

	/// <summary>Every <see cref="QueueWaitTicksFor"/> added up but <see cref="QueueWaitReason.Present"/>'s (pacing): the stalls.</summary>
	public long QueueWaitTicks
	{
		get
		{
			long ticks = 0;
			for ( int i = 0; i < QueueWaitReasons; i++ )
			{
				if ( i != (int)QueueWaitReason.Present ) ticks += Interlocked.Read( ref queueWaitTicks[i] );
			}

			return ticks;
		}
	}

	/// <summary>Add a wait's ticks (what <see cref="DeviceQueue.Wait"/> returned) to <paramref name="reason"/>.</summary>
	void Waited( QueueWaitReason reason, long ticks )
	{
		if ( ticks <= 0 ) return;
		Interlocked.Add( ref queueWaitTicks[(int)reason], ticks );
		Interlocked.Increment( ref queueWaitCounts[(int)reason] );
	}

	/// <summary>
	/// Wait for everything submitted to both queues, counted as <paramref name="reason"/>. Whether the GPU is seen to have
	/// finished it: false once the device is lost, by the driver or a host timeout (<see cref="IsHung"/>), when what was
	/// submitted may still be running, so nothing it may read can change.
	/// </summary>
	bool WaitSubmitted( QueueWaitReason reason )
	{
		var (graphics, compute) = (graphicsQueue.Submitted, computeQueue.Submitted);
		Waited( reason, graphicsQueue.Wait( graphics ) );
		if ( computeQueue != graphicsQueue ) Waited( reason, computeQueue.Wait( compute ) );
		return SeenToFinish( new SyncPoint( QueueType.Graphics, graphics ) ) && SeenToFinish( new SyncPoint( QueueType.Compute, compute ) );
	}

	/// <summary>
	/// Whether the GPU is seen to have reached <paramref name="point"/> on a device that's still there. Lost is asked after
	/// the timeline is read, as reading it can find the device lost (the timeline past what was submitted) and give the
	/// point as reached.
	/// </summary>
	internal bool SeenToFinish( SyncPoint point ) => IsComplete( point ) && !IsLost;
}
