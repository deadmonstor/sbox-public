using Borealis.Gpu.Vulkan;
using System.Diagnostics;
using System.Threading;

namespace Borealis.Gpu;

public sealed partial class Device
{
	sealed record LossDetails( string Call, string Result, QueueType Queue, ulong Frame );
	LossDetails lossDetails;

	// Whether the driver lost the device: a call returned VK_ERROR_DEVICE_LOST, or it signalled everything pending
	volatile bool driverLost;

	// Whether a call returned VK_ERROR_DEVICE_LOST: only then may the driver's fault report be read
	volatile bool lostReturned;

	/// <summary>
	/// Whether the device is lost: a queue call returned <c>VK_ERROR_DEVICE_LOST</c>, or the GPU stopped reaching what was
	/// waited for (<see cref="HangSeconds"/>, which keeps what's in flight until the GPU is seen to finish it). Nothing submitted finishes after it; waits return at once and submissions
	/// throw a <see cref="GpuException"/> whose <see cref="GpuException.IsDeviceLost"/> is set.
	/// </summary>
	public bool IsLost => Volatile.Read( ref lossDetails ) is not null;

	/// <summary>
	/// Whether the device was taken as lost on the host's word alone: a wait or an acquire ran past <see cref="HangSeconds"/>
	/// while the driver only said it timed out. Nothing more is submitted, as for any loss, but what was submitted may still be
	/// running: its command lists and destroyed resources are kept until the GPU reaches them or the device is disposed.
	/// </summary>
	internal bool IsHung => IsLost && !driverLost;

	// Observe the loss latch first. Once lost, only native confirmation can make abandoning unfinished work safe.
	internal bool LossAllowsRetirement( string call )
	{
		if ( !IsLost ) return false;
		if ( !driverLost ) ThrowIfLost( call );
		return true;
	}

	/// <summary>
	/// After a timeline query failed with <paramref name="result"/> while the device is already lost: true when the driver
	/// says it's lost (everything submitted is done then), false for anything else.
	/// </summary>
	internal bool DriverSaysLost( VkResult result, string call, QueueType queue = QueueType.Graphics )
	{
		if ( result != VkResult.ErrorDeviceLost ) return false;
		lostReturned = true;
		MarkLost( $"{call} returned VK_ERROR_DEVICE_LOST", byDriver: true, call: call, queue: queue );
		return true;
	}

	/// <summary>
	/// What the device said when it was lost, taken at that moment: the call that saw it, the driver's fault report and the
	/// last lists submitted (<see cref="DescribeRecentSubmissions"/>). Null while it isn't lost.
	/// </summary>
	public string LostReport { get; private set; }

	/// <summary>
	/// How long a wait for the GPU may go without it reaching the value before the device is taken as lost. A Windows GPU
	/// timeout resets the device after about 2 s and Linux's after about 10 s; a wait still going well after that is waiting
	/// for something that will never be signalled.
	/// </summary>
	public double HangSeconds { get; set; } = 20;

	/// <summary>How long a wait goes before it's said once in the device's messages, with what was in flight.</summary>
	const double SlowWaitSeconds = 5;

	/// <summary>
	/// Take the device as lost (once): note what it was doing, tell the message callback, and from now on stop waiting for
	/// the GPU. <paramref name="call"/> is the call that saw it (the report's failing call and <c>gpu_crash_call</c> tag),
	/// <paramref name="result"/> what it returned (VK_ERROR_DEVICE_LOST by default), and <paramref name="queue"/> the queue
	/// it was about.
	/// </summary>
	internal void MarkLost( string reason, bool byDriver = false, string call = null, string result = null, QueueType queue = QueueType.Graphics )
	{
		if ( byDriver ) driverLost = true;
		if ( IsLost ) return;
		var details = new LossDetails( call, result ?? (byDriver ? "VK_ERROR_DEVICE_LOST" : null), queue, FrameNumber );
		if ( Interlocked.CompareExchange( ref lossDetails, details, null ) is not null ) return;

		string report;
		try { report = DescribeRecentSubmissions(); }
		catch ( Exception e ) { report = $"(couldn't describe the recent submissions: {e.Message})"; }

		LostReport = $"{reason}\n{report}";
		try { message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.DeviceLost", $"Device lost: {reason}" ) ); }
		catch ( Exception ) { } // An observer cannot interfere with loss handling.
	}

	/// <summary>A warning in the device's messages.</summary>
	internal void Warn( string id, string text ) => message?.Invoke( new DeviceMessage( MessageSeverity.Warning, id, text ) );

	/// <summary>Throw for a failed Vulkan call, taking the device as lost first when that's why it failed.</summary>
	internal void Check( VkResult result, string call, QueueType queue = QueueType.Graphics )
	{
		if ( result == VkResult.ErrorDeviceLost )
		{
			lostReturned = true;
			MarkLost( $"{call} returned VK_ERROR_DEVICE_LOST", byDriver: true, call: call, queue: queue );
		}

		result.Check( call );
	}

	/// <summary>Throw if the device is lost, before work that would go to it.</summary>
	internal void ThrowIfLost( string call )
	{
		if ( IsLost ) throw new GpuException( call, VkResult.ErrorDeviceLost );
	}

	/// <summary>
	/// Wait on the CPU for a queue's timeline to reach <paramref name="value"/>, in slices: said once in the messages after
	/// <see cref="SlowWaitSeconds"/>, and the device taken as lost after <see cref="HangSeconds"/>. Returns at once when the
	/// device is lost.
	/// </summary>
	internal unsafe void WaitForTimeline( DeviceQueue queue, ulong value )
	{
		var semaphore = queue.Timeline;
		var info = new VkSemaphoreWaitInfo { sType = VkStructureType.SemaphoreWaitInfo, semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
		var start = Stopwatch.GetTimestamp();
		var progress = start;
		var completed = queue.CompletedSeen;
		var said = false;
		using var _ = Enter( "vkWaitSemaphores" );

		while ( !IsLost )
		{
			var result = Vk.vkWaitSemaphores( Vk.Device, &info, 500_000_000 );
			if ( result == VkResult.Success ) return;
			if ( result != VkResult.Timeout )
			{
				Check( result, "vkWaitSemaphores", queue.Type );
				return;
			}

			var current = queue.Completed;
			if ( IsLost || current >= value ) return;
			if ( current > completed )
			{
				completed = current;
				progress = Stopwatch.GetTimestamp();
			}

			var waited = Stopwatch.GetElapsedTime( start ).TotalSeconds;
			var stalled = Stopwatch.GetElapsedTime( progress ).TotalSeconds;
			if ( stalled >= HangSeconds )
			{
				MarkLost( $"The GPU didn't reach {queue.Type} {value} (completed {completed}, stalled {stalled:F0} s)", call: "host_timeout", result: $"no progress in {stalled:F0} s (vkWaitSemaphores)", queue: queue.Type );
				return;
			}

			if ( !said && waited >= SlowWaitSeconds )
			{
				said = true;
				message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.SlowWait", $"Waited {waited:F0} s for {queue.Type} {value} (completed {queue.CompletedSeen}): {DescribeRecentSubmissions()}" ) );
			}
		}
	}
}
