using Borealis;
using System.Threading;

namespace BorealisTests;

/// <summary>
/// The main thread's wait for a worker's segment (a child view submitting its parent's shadow segments first) ends as soon
/// as the segment is recorded, not a sleep later.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RecordWaitTests
{
	[TestMethod]
	public void SegmentWaitDisablesSleeping()
	{
		Assert.AreEqual( -1, FrameRecorder.RecordWaitSleepThreshold, "SpinWait must never escalate to a millisecond sleep" );
	}

	[TestMethod]
	public void SegmentWaitReturnsAfterPublication()
	{
		var state = 1;
		using var waiting = new ManualResetEventSlim();
		var worker = new Thread( () =>
		{
			waiting.Wait();
			Volatile.Write( ref state, FrameRecorder.RecordedState );
		} )
		{ IsBackground = true };
		worker.Start();
		FrameRecorder.WaitRecorded( ref state, waiting.Set );
		worker.Join();
		Assert.IsTrue( waiting.IsSet, "entered the pending-state path before publication" );

		// Already-published segments take the same ready-state path without a producer.
		FrameRecorder.WaitRecorded( ref state, () => Assert.Fail( "already-published segments must not wait" ) );
	}
}
