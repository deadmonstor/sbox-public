using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// The pass timer's scopes belong to the frame they began in: a scene can start recording before the engine's frame
/// moves the device on (a scene panel drawn before the window acquires), so a scope can end after the next frame began.
/// </summary>
[TestClass]
public class PassTimerTests : GpuTest
{
	[TestMethod]
	public void AScopeEndsInTheFrameItBeganIn()
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var list = Device.BeginCommandList( QueueType.Graphics, "Timed" );
		timer.ResetIn( list );
		var scope = timer.Begin( list, "Layer", PassTimer.ScopeKind.Pass );

		timer.BeginFrame( 2 );
		timer.End( list, scope );
		Device.Submit( list );
		Device.WaitIdle();

		var timings = new List<PassTimer.Timing>();
		Assert.IsTrue( timer.TryRead( 1, timings ) );
		Assert.AreEqual( 1, timings.Count );
		Assert.AreEqual( "Layer", timings[0].Name );
		Assert.IsTrue( timings[0].Ms >= 0 );

		Assert.IsTrue( timer.TryRead( 2, timings ) );
		Assert.AreEqual( 0, timings.Count );
	}

	/// <summary>
	/// A scope begun while another of its list's is open is nested in it (light binning inside setup); one in another list
	/// that runs meanwhile isn't, whatever its timestamps (async compute beside graphics), nor is the list's own scope's.
	/// </summary>
	[TestMethod]
	public void NestingFollowsTheList()
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var graphics = Device.BeginCommandList( QueueType.Graphics, "Graphics" );
		timer.ResetIn( graphics );
		var list = timer.Begin( graphics, "List", PassTimer.ScopeKind.List );
		var setup = timer.Begin( graphics, "Setup", PassTimer.ScopeKind.Pass );
		var other = Device.BeginCommandList( QueueType.Graphics, "Other" );
		var beside = timer.Begin( other, "Beside", PassTimer.ScopeKind.Pass );
		var binning = timer.Begin( graphics, "Light binning", PassTimer.ScopeKind.Pass );
		timer.End( graphics, binning );
		timer.End( other, beside );
		timer.End( graphics, setup );
		var after = timer.Begin( graphics, "After", PassTimer.ScopeKind.Pass );
		timer.End( graphics, after );
		timer.End( graphics, list );
		Device.Submit( other );
		Device.Submit( graphics );
		Device.WaitIdle();

		var timings = new List<PassTimer.Timing>();
		Assert.IsTrue( timer.TryRead( 1, timings ) );
		bool Nested( string name ) => timings.Single( t => t.Name == name ).Nested;
		Assert.IsTrue( Nested( "Light binning" ), "inside setup, in its list" );
		Assert.IsFalse( Nested( "Setup" ), "inside only the list's own scope" );
		Assert.IsFalse( Nested( "Beside" ), "in another list" );
		Assert.IsFalse( Nested( "After" ), "after setup ended" );
	}

	/// <summary>
	/// A frame's queries are reset as it begins, so a list that reaches the GPU before the one that would have reset them
	/// writes reset queries (validation fails the test otherwise).
	/// </summary>
	[TestMethod]
	public void ListsTimeInAnyOrder()
	{
		if ( !Device.Capabilities.Timestamps || !Device.Capabilities.HostQueryReset ) Assert.Inconclusive( "No timestamps or host query resets on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var first = Device.BeginCommandList( QueueType.Graphics, "Recorded first" );
		timer.ResetIn( first );
		var firstScope = timer.Begin( first, "First", PassTimer.ScopeKind.List );
		var second = Device.BeginCommandList( QueueType.Graphics, "Recorded second" );
		var secondScope = timer.Begin( second, "Second", PassTimer.ScopeKind.List );
		timer.End( second, secondScope );
		timer.End( first, firstScope );

		Device.Submit( second );
		Device.Submit( first );
		Device.WaitIdle();

		var timings = new List<PassTimer.Timing>();
		Assert.IsTrue( timer.TryRead( 1, timings ) );
		Assert.AreEqual( 2, timings.Count );
	}

	[TestMethod]
	[DataRow( QueueType.Graphics, false )]
	[DataRow( QueueType.Graphics, true )]
	[DataRow( QueueType.Compute, true )]
	public void ReusingASlotWaitsForItsBatchedList( QueueType queue, bool carryList )
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );
		if ( queue == QueueType.Compute && !Device.Capabilities.AsyncCompute ) Assert.Inconclusive( "No async compute queue on this device" );

		using var timer = new PassTimer( Device, statistics: true );
		Device.BeginFrame();
		timer.BeginFrame( 1 );
		var list = Device.BeginCommandList( queue, "Timed" );
		timer.ResetIn( list );
		var scope = timer.Begin( list, "Pass", PassTimer.ScopeKind.Pass );
		if ( carryList )
		{
			// The device has retired the frame where the scope began, but the recording is carried forward.
			for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
			timer.BeginFrame( 2 );
		}

		timer.End( list, scope );
		// Batching makes completion impossible until the timer flushes, regardless of GPU speed.
		var submitted = Device.SubmitLater( list );
		timer.BeginFrame( 1 + PassTimer.Slots );

		Assert.IsTrue( Device.IsComplete( submitted ), "the slot's last list finished before its queries were reset" );
		Assert.AreEqual( 1, timer.SlotWaits );
	}

	[TestMethod]
	public void AnUnsubmittedListKeepsItsSlotUntilItCanBeReused()
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var early = Device.BeginCommandList( QueueType.Graphics, "Early" );
		timer.ResetIn( early );
		var earlyScope = timer.Begin( early, early.Name, PassTimer.ScopeKind.List );
		timer.End( early, earlyScope );
		Device.Wait( Device.Submit( early ) );

		var late = Device.BeginCommandList( QueueType.Graphics, "Late" );
		var lateScope = timer.Begin( late, late.Name, PassTimer.ScopeKind.List );
		var skipped = 1 + PassTimer.Slots;
		Assert.IsFalse( timer.BeginFrame( skipped ) );
		Assert.AreEqual( -1, timer.Begin( late, "Untimed", PassTimer.ScopeKind.List ) );
		timer.End( late, lateScope );
		Device.Wait( Device.Submit( late ) );

		var timings = new List<PassTimer.Timing>();
		Assert.IsFalse( timer.TryRead( skipped, timings ) );
		// Resetting the slot on the skipped frame would have erased the early list's timestamps.
		Assert.IsTrue( timer.TryRead( 1, timings ) );
		CollectionAssert.AreEquivalent( new[] { "Early", "Late" }, timings.Select( t => t.Name ).ToArray() );

		var resumed = skipped + PassTimer.Slots;
		Assert.IsTrue( timer.BeginFrame( resumed ) );
		var next = Device.BeginCommandList( QueueType.Graphics, "Resumed" );
		timer.ResetIn( next );
		var nextScope = timer.Begin( next, next.Name, PassTimer.ScopeKind.List );
		timer.End( next, nextScope );
		Device.Wait( Device.Submit( next ) );
		Assert.IsTrue( timer.TryRead( resumed, timings ) );
		Assert.AreEqual( "Resumed", timings.Single().Name );
	}

	[TestMethod]
	public void ReusingACompletedSlotLeavesUntimedListsBatched()
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var list = Device.BeginCommandList( QueueType.Graphics, "Timed" );
		timer.ResetIn( list );
		var scope = timer.Begin( list, "List", PassTimer.ScopeKind.List );
		timer.End( list, scope );
		Device.Wait( Device.Submit( list ) );

		var untimed = Device.BeginCommandList( QueueType.Graphics, "Untimed" );
		var submitted = Device.SubmitLater( untimed );
		timer.BeginFrame( 1 + PassTimer.Slots );

		Assert.IsTrue( Device.LastFlushed( QueueType.Graphics ).Value < submitted.Value, "reusing the slot must not flush unrelated work" );
		Device.Wait( submitted );
	}

	/// <summary>
	/// A scope that ends in another list than it began in (the recording that took over): that list writes the slot's end
	/// timestamp, so reusing the slot waits for it too, though the list the scope began in has long finished.
	/// </summary>
	[TestMethod]
	public void ReusingASlotWaitsForTheListAScopeEndedIn()
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var first = Device.BeginCommandList( QueueType.Graphics, "First" );
		timer.ResetIn( first );
		var scope = timer.Begin( first, "Pass", PassTimer.ScopeKind.Own, count: false );
		Device.Wait( Device.Submit( first ) );

		var second = Device.BeginCommandList( QueueType.Graphics, "Second" );
		timer.End( second, scope );
		// Batched: it can't have finished until the timer flushes it
		var submitted = Device.SubmitLater( second );
		Assert.IsTrue( timer.BeginFrame( 1 + PassTimer.Slots ) );

		Assert.IsTrue( Device.IsComplete( submitted ), "the list that wrote the scope's end finished before the slot's queries were reset" );
		Assert.AreEqual( 1, timer.SlotWaits );
	}

	/// <summary>
	/// The list a scope ends in is still recording when the slot comes round again: the slot isn't reset, and the scope's
	/// frame still reads once that list is done.
	/// </summary>
	[TestMethod]
	public void AScopeEndingInAnUnsubmittedListKeepsItsSlot()
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var first = Device.BeginCommandList( QueueType.Graphics, "First" );
		timer.ResetIn( first );
		var scope = timer.Begin( first, "Pass", PassTimer.ScopeKind.Own, count: false );
		Device.Wait( Device.Submit( first ) );

		var second = Device.BeginCommandList( QueueType.Graphics, "Second" );
		timer.End( second, scope );
		Assert.IsFalse( timer.BeginFrame( 1 + PassTimer.Slots ) );
		Device.Wait( Device.Submit( second ) );

		var timings = new List<PassTimer.Timing>();
		Assert.IsTrue( timer.TryRead( 1, timings ) );
		Assert.AreEqual( "Pass", timings.Single().Name );
		Assert.IsTrue( timer.BeginFrame( 1 + 2 * PassTimer.Slots ) );
	}

	/// <summary>
	/// A scope's handle from before its slot was reused is refused: ending it writes nothing into the reused slot, and its
	/// list doesn't hold the slot's next reuse back.
	/// </summary>
	[TestMethod]
	public void EndingAScopeFromBeforeItsSlotWasReusedDoesNothing()
	{
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		using var timer = new PassTimer( Device );
		timer.BeginFrame( 1 );
		var first = Device.BeginCommandList( QueueType.Graphics, "First" );
		timer.ResetIn( first );
		var stale = timer.Begin( first, "Stale", PassTimer.ScopeKind.Own, count: false );
		Device.Wait( Device.Submit( first ) );

		var reused = 1 + PassTimer.Slots;
		Assert.IsTrue( timer.BeginFrame( reused ) );
		var current = Device.BeginCommandList( QueueType.Graphics, "Current" );
		timer.ResetIn( current );
		var live = timer.Begin( current, "Live", PassTimer.ScopeKind.Own, count: false );

		// Still recording when the slot comes round again: had it been taken as a writer, the slot couldn't be reused
		var late = Device.BeginCommandList( QueueType.Graphics, "Late" );
		timer.End( late, stale );
		timer.End( current, live );
		Device.Wait( Device.Submit( current ) );

		var timings = new List<PassTimer.Timing>();
		Assert.IsTrue( timer.TryRead( reused, timings ) );
		Assert.AreEqual( "Live", timings.Single().Name );
		Assert.IsTrue( timer.BeginFrame( reused + PassTimer.Slots ) );
		late.Discard();
	}
}
