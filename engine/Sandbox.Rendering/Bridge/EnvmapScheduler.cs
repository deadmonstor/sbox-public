using System.Runtime.CompilerServices;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// Which envmap probes Borealis captures, and when (<see cref="ISceneRenderer.RenderEnvmaps"/>): those the scene camera
/// can see something in, the most needed first, within a time budget a frame. Native captures the first dirty probe
/// every frame, seen or not; a map's 141 probes cost Borealis frames of 80-230 ms each after a load.
/// See basalt-status designs/slangcompile.md ("On-demand envmap captures").
/// </summary>
internal sealed class EnvmapScheduler( SceneBridge bridge )
{
	/// <summary>Milliseconds of capturing each frame earns; a capture runs while there's credit, its cost taken off.</summary>
	public static float BudgetMs { get; set; } = 4;

	/// <summary>
	/// Milliseconds of capturing each frame earns when the faces render in the window's drawing (<see cref="FacesInDrawing"/>):
	/// the render thread's frame has less to spare than the main thread's. A face starts whenever there's credit, so frames
	/// average this and none pays much more than one face.
	/// </summary>
	public static float DrawingBudgetMs { get; set; } = 1.5f;

	/// <summary>
	/// Seconds after a loading screen has gone during which captures earn <see cref="AfterLoadBudgetMs"/> a frame. A load
	/// leaves every probe's bounces to capture once the game ticks (four each with MultiBounce: Construct's 141 probes, the view
	/// brightening in steps as those it sees come in), and its first frames have time to spare.
	/// </summary>
	public static float AfterLoadSeconds { get; set; } = 4;

	/// <summary>The budget a frame earns in the <see cref="AfterLoadSeconds"/> after a load, either budget's when larger.</summary>
	public static float AfterLoadBudgetMs { get; set; } = 6;

	/// <summary>
	/// The budget a frame earns while any of the scene's probes waits for its first capture, any other's when larger: a load
	/// leaves every probe to capture (Construct's 141), and until each has been, the reflections it lights are black. Several
	/// captures start a frame when their faces fit it (<see cref="SceneBridge.FaceMs"/>), those the camera sees first, then
	/// the rest, nearest first.
	/// </summary>
	public static float FirstCaptureBudgetMs { get; set; } = 20;

	/// <summary>
	/// The frame time first captures fill frames up to (<see cref="FirstCaptureBudgetMs"/> at most, the usual budget at
	/// least): the last frame's time less what its drawing spent on faces is what the frame takes without them.
	/// </summary>
	public static float FirstCaptureFrameMs { get; set; } = 25;

	/// <summary>
	/// Milliseconds of captures a frame takes while a loaded scene waits behind its loading screen for its probes' first captures
	/// (<see cref="BorealisGpuRenderBackend.RevealWhenDrawn(Scene)"/>): captures start until it's spent, rather than one a frame.
	/// </summary>
	public static float RevealBudgetMs { get; set; } = 50;

	/// <summary>
	/// Whether probes capture behind a loading screen once its scene has loaded, while the screen waits for the scene's first
	/// frames (off, unless the screen waits for the captures too: <see cref="BorealisGpuRenderBackend.RevealCaptureSeconds"/>).
	/// No probe's load waits for them then, and the game window captures every probe in its first seconds after the screen
	/// goes; captured behind it they only made the load's last frames longer (Construct: two, 0.2-0.7 s).
	/// </summary>
	public static bool CapturesBehindLoadedScreen { get; set; }

	/// <summary>Off: native's order (the first dirty probe every frame, seen or not). For comparisons.</summary>
	public static bool Enabled { get; set; } = true;

	/// <summary>Whether a capture's faces spread over frames within the budget (on), rather than all six in its first frame.</summary>
	public static bool SpreadFaces { get; set; } = true;

	/// <summary>
	/// Whether a spread capture's faces render in the game window's drawing (on): on the render thread when the frame is handed
	/// to it, rather than on the main thread where the frame's output captures. For comparisons.
	/// </summary>
	public static bool FacesInDrawing { get; set; } = true;

	// Probes captured at least once: their later captures (bounces, refreshes) wait behind first ones
	sealed record CapturedProbe( Texture Target );
	readonly ConditionalWeakTable<EnvmapProbe, CapturedProbe> captured = new();

	bool WasCaptured( EnvmapProbe probe )
		=> captured.TryGetValue( probe, out var known ) && ReferenceEquals( known.Target, probe.CaptureTarget );

	readonly System.Collections.Concurrent.ConcurrentQueue<(EnvmapProbe Probe, Texture Target, bool Quick, bool Complete)> completed = new();

	void FinishCaptures()
	{
		while ( completed.TryDequeue( out var result ) )
		{
			if ( !result.Probe.FinishScheduledCapture( result.Target, result.Complete ) ) continue;
			MarkCaptured( result.Probe );
			SetQuick( result.Probe, result.Quick );
			Captures++;
		}
	}

	bool CanSchedule( EnvmapProbe probe )
		=> probe.IsValid && !probe.CapturePending && (bridge is null || probe.CaptureTarget is { IsValid: true, UAVAccess: true });

	readonly record struct Candidate( EnvmapProbe Probe, int Rank, float Score, float Distance, int Ordinal );
	readonly List<EnvmapProbe> dirty = new();
	readonly List<Candidate> work = new();

	/// <summary>
	/// Whether a probe's first capture after a load is quick (<see cref="SceneBridge.QuickCapture"/>: no small objects, no sun
	/// shadows) and refined by a full one once every probe has its first.
	/// </summary>
	public static bool QuickFirstCaptures { get; set; } = true;

	float credit;
	float earnedCredit;
	ulong serialCaptureFrame = ulong.MaxValue;
	float lastCost = 12;

	// When the scheduler's last frame started, how long that frame took, and what its drawing spent on faces
	long frameStart;
	float frameMs, frameDrawnMs;

	// The engine frame the scheduler last ran in: it runs once for each scene (Scene.RenderAllEnvmaps)
	ulong ranFrame;

	/// <summary>Captures made, and how long they took, since the counters were last read. For measuring.</summary>
	public int Captures { get; private set; }

	/// <summary>Milliseconds spent capturing; see <see cref="Captures"/>.</summary>
	public double CaptureMs { get; private set; }

	/// <summary>Capture what <paramref name="scene"/> needs this frame.</summary>
	public void Run( Scene scene )
	{
		FinishCaptures();
		// Behind a loading screen nothing's on screen, and a probe's OnLoad waits for its first capture: every dirty probe
		// is needed, one a frame as native. So it is without a camera to see from: none, or one not enabled yet (or any
		// more), whose scene camera isn't made
		var camera = scene.Camera;
		if ( bridge is not null )
		{
			// Once a frame, whichever scenes run: what the last frame's drawing spent on faces comes off the credit now the
			// render thread has joined, and nothing is left for this frame's drawing until a scene's run leaves it
			if ( ranFrame != Application.FrameCount )
			{
				ranFrame = Application.FrameCount;
				earnedCredit = 0;
				var drawn = (float)bridge.TakeDrawnMs();
				var now = System.Diagnostics.Stopwatch.GetTimestamp();
				frameMs = frameStart == 0 ? 0 : (float)System.Diagnostics.Stopwatch.GetElapsedTime( frameStart, now ).TotalMilliseconds;
				frameStart = now;
				frameDrawnMs = drawn;
				credit -= drawn;
				CaptureMs += drawn;
				bridge.DrawingBudgetMs = 0;
				bridge.FacesInDrawing = false;
			}

			// Captures to come keep the faces' render systems and targets (rather than freeing them when idle and making them
			// again, the driver's allocations, at the next capture)
			if ( scene.HasEnvmapProbes ) bridge.KeepCaptures();
		}

		if ( !Enabled || camera is not { IsValid: true, SceneCamera: not null } || BorealisGpuRenderBackend.GameLoading( scene ) )
		{
			if ( WaitsForScreen( scene ) ) return;
			if ( serialCaptureFrame == Application.FrameCount ) return;
			if ( !scene.HasEnvmapProbes ) return;

			// Loaded and waiting behind the screen for its first frames and these captures (BorealisGpuRenderBackend.Revealing):
			// as many as fit RevealBudgetMs, the screen's frames having nothing else to do
			var revealing = Enabled && BorealisGpuRenderBackend.Revealing == scene;
			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			foreach ( var envmap in scene.EnvmapProbes() )
			{
				if ( !envmap.Dirty || !CanSchedule( envmap ) ) continue;
				serialCaptureFrame = Application.FrameCount;
				Capture( envmap );
				if ( !revealing || System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds >= RevealBudgetMs ) break;
			}

			FinishCaptures();
			return;
		}

		// In the game window a capture's faces render in the frame's drawing, on the render thread when the frame is handed to it,
		// within the credit: what the last frame's drawing spent comes off it now the render thread has joined
		var inDrawing = FacesInDrawing && SpreadFaces && bridge is not null && !Application.IsEditor && Sandbox.Engine.GameWindow.Current?.Borealis is not null;
		if ( inDrawing ) bridge.FacesInDrawing = true;

		bool firsts = SnapshotDirty( scene );
		try
		{
			Schedule( scene, camera, inDrawing, firsts );
		}
		finally
		{
			dirty.Clear();
			work.Clear();
		}
	}

	void Schedule( Scene scene, CameraComponent camera, bool inDrawing, bool firsts )
	{
		var budget = FrameBudget( inDrawing, firsts );
		if ( firsts ) budget = Math.Max( FrameBudget( inDrawing ), Math.Min( budget, FirstCaptureFit( frameMs, frameDrawnMs ) ) );
		// Multiple scenes can raise the frame's grant, but none can refill what earlier calls already spent.
		var nextCredit = credit + Math.Max( budget - earnedCredit, 0 );
		earnedCredit = Math.Max( earnedCredit, budget );
		credit = inDrawing ? Math.Min( nextCredit, earnedCredit ) : Math.Min( nextCredit, Math.Max( earnedCredit, lastCost * 2 ) );
		if ( credit <= 0 ) return;


		if ( (dirty.Count != 0 || scene.QuickEnvmaps.Count != 0) && (bridge is null || bridge.CanEnqueueCapture && bridge.QueuedFaces * bridge.FaceMs < credit) )
		{
			Rank( scene, camera );
			foreach ( var candidate in work )
			{
				if ( bridge is not null && (!bridge.CanEnqueueCapture || bridge.QueuedFaces * bridge.FaceMs >= credit) ) break;
				if ( !CanSchedule( candidate.Probe ) ) continue;
				Capture( candidate.Probe, spread: true );
				if ( bridge is null || credit <= 0 ) break;
			}
		}
		if ( bridge is { CaptureSpread: true } && !inDrawing )
		{
			var ms = (float)bridge.ContinueSpreadCapture( credit );
			credit -= ms;
			CaptureMs += ms;
		}

		FinishCaptures();
		if ( inDrawing && bridge.CaptureSpread ) bridge.DrawingBudgetMs = credit;
	}

	/// <summary>
	/// Whether <paramref name="scene"/>'s probes wait for its loading screen to go (<see cref="CapturesBehindLoadedScreen"/>):
	/// no loading task is left (<see cref="Scene.HasLoadingTasks"/>), so no probe's load waits for a capture, the screen doesn't
	/// wait for them, and the game window captures them in its drawing once it's gone. Also while the load still waits for its
	/// content: captured then, a probe drew the world with its models still coming in, one a frame, 30-100 ms of each of
	/// Construct's loading frames.
	/// </summary>
	internal bool WaitsForScreen( Scene scene ) => Enabled && !CapturesBehindLoadedScreen && LoadingScreen.IsVisible && !scene.HasLoadingTasks
		&& BorealisGpuRenderBackend.RevealCaptureSeconds <= 0 && FacesInDrawing && SpreadFaces && bridge is not null && !Application.IsEditor
		&& Sandbox.Engine.GameWindow.Current?.Borealis is not null;

	/// <summary>The next probe in scheduling order, without submitting any capture.</summary>
	internal EnvmapProbe Next( Scene scene, CameraComponent camera )
	{
		SnapshotDirty( scene );
		try
		{
			Rank( scene, camera );
			return work.Count > 0 ? work[0].Probe : null;
		}
		finally
		{
			dirty.Clear();
			work.Clear();
		}
	}

	// Dirty is a public mutable field. Read it once even when there are no quick refinements.
	bool SnapshotDirty( Scene scene )
	{
		var probes = scene.EnvmapProbeList;
		if ( probes is null ) return false;
		bool first = false;
		for ( int i = 0; i < probes.Count; i++ )
		{
			if ( probes[i] is not EnvmapProbe { Dirty: true } probe || !CanSchedule( probe ) ) continue;
			dirty.Add( probe );
			first |= !WasCaptured( probe );
		}
		return first;
	}

	void Rank( Scene scene, CameraComponent camera )
	{
		work.Clear();
		if ( dirty.Count == 0 && scene.QuickEnvmaps.Count == 0 ) return;
		var frustum = camera.GetFrustum();
		var eye = camera.WorldPosition;
		float bestRefresh = 0;
		foreach ( var probe in dirty )
		{
			if ( !CanSchedule( probe ) ) continue;
			bool first = !WasCaptured( probe );
			float score = Coverage( probe, frustum, eye ) * (first ? 4 : 1);
			if ( first ) work.Add( new( probe, 1, score, eye.DistanceSquared( probe.WorldPosition ), work.Count ) );
			else if ( score > 0 )
			{
				work.Add( new( probe, 2, score, 0, work.Count ) );
				bestRefresh = Math.Max( bestRefresh, score );
			}
			else if ( scene.QuickEnvmaps.Contains( probe ) )
				work.Add( new( probe, 3, 0, eye.DistanceSquared( probe.WorldPosition ), work.Count ) );
		}

		foreach ( var probe in scene.QuickEnvmaps )
		{
			if ( !probe.Dirty && CanSchedule( probe ) && WasCaptured( probe ) )
				work.Add( new( probe, 3, 0, eye.DistanceSquared( probe.WorldPosition ), work.Count ) );
		}

		// A visible first capture wins when the camera needs it more than any refresh. Otherwise give the nearest
		// never-captured probes (including offscreen ones) priority over refreshes, as in the single-choice scheduler.
		for ( int i = 0; i < work.Count; i++ )
			if ( work[i] is { Rank: 1, Score: > 0 } entry && entry.Score >= bestRefresh ) work[i] = entry with { Rank = 0 };

		work.Sort( static ( a, b ) =>
		{
			int rank = a.Rank.CompareTo( b.Rank );
			if ( rank != 0 ) return rank;
			int priority = a.Rank is 0 or 2 ? b.Score.CompareTo( a.Score ) : a.Distance.CompareTo( b.Distance );
			return priority != 0 ? priority : a.Ordinal.CompareTo( b.Ordinal );
		} );
	}

	/// <summary>The dirty probe with the most screen coverage, weighting first captures four times refreshes.</summary>
	internal EnvmapProbe Pick( Scene scene, CameraComponent camera )
	{
		var probes = scene.EnvmapProbeList;
		if ( probes is not { Count: > 0 } ) return null;
		var frustum = camera.GetFrustum();
		var eye = camera.WorldPosition;
		EnvmapProbe best = null;
		float bestScore = 0;
		for ( int i = 0; i < probes.Count; i++ )
		{
			if ( probes[i] is not EnvmapProbe { Dirty: true } probe || !CanSchedule( probe ) ) continue;
			float score = Coverage( probe, frustum, eye ) * (WasCaptured( probe ) ? 1 : 4);
			if ( score <= bestScore ) continue;
			best = probe;
			bestScore = score;
		}
		return best;
	}

	static float Coverage( EnvmapProbe probe, in Frustum frustum, Vector3 eye )
	{
		var transform = probe.WorldTransform;
		var bounds = probe.Bounds;
		var center = transform.PointToWorld( bounds.Center );
		var radius = bounds.Size.Length * 0.5f * MathF.Max( MathF.Abs( transform.Scale.x ), MathF.Max( MathF.Abs( transform.Scale.y ), MathF.Abs( transform.Scale.z ) ) );
		if ( !frustum.IsInside( center, radius, true ) ) return 0;
		var distance = eye.Distance( center ) - radius;
		return distance <= 1 ? 1000f : radius / distance;
	}

	/// <summary>
	/// Milliseconds of capturing a frame earns: in the window's drawing or not, more just after a load, and more while
	/// probes wait for their first capture (<paramref name="firstCaptures"/>).
	/// </summary>
	internal static float FrameBudget( bool inDrawing, bool firstCaptures = false )
	{
		var budget = inDrawing ? DrawingBudgetMs : BudgetMs;
		if ( LoadingScreen.SinceHidden < AfterLoadSeconds ) budget = Math.Max( budget, AfterLoadBudgetMs );
		return firstCaptures ? Math.Max( budget, FirstCaptureBudgetMs ) : budget;
	}

	/// <summary>
	/// Milliseconds of first captures a frame has room for: <see cref="FirstCaptureFrameMs"/> less what the last frame took
	/// without its faces (<paramref name="frameMs"/> less <paramref name="drawnMs"/>). Unbounded before the first frame's
	/// time is known.
	/// </summary>
	internal static float FirstCaptureFit( float frameMs, float drawnMs ) => frameMs <= 0 ? float.MaxValue : FirstCaptureFrameMs - Math.Max( frameMs - drawnMs, 0 );

	/// <summary>Count <paramref name="envmap"/> as captured: its next capture is a refresh. For tests.</summary>
	internal void MarkCaptured( EnvmapProbe envmap ) => captured.AddOrUpdate( envmap, new( envmap.CaptureTarget ) );

	/// <summary>Count <paramref name="envmap"/>'s last capture as quick: it's refined once every probe has its first. For tests.</summary>
	internal void MarkQuick( EnvmapProbe envmap ) => SetQuick( envmap, true );

	static void SetQuick( EnvmapProbe envmap, bool isQuick )
	{
		if ( envmap.Scene is not { } scene ) return;
		if ( isQuick && envmap.Active ) scene.QuickEnvmaps.Add( envmap );
		else scene.QuickEnvmaps.Remove( envmap );
	}

	void Capture( EnvmapProbe envmap, bool spread = false )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var spreads = spread && SpreadFaces;
		var isQuick = bridge is not null && spreads && QuickFirstCaptures && !WasCaptured( envmap );
		var target = envmap.CaptureTarget;
		if ( bridge is not null && (target is null || !target.UAVAccess) ) return;
		if ( bridge is not null )
		{
			bridge.SpreadCaptureMs = spreads ? Math.Max( credit, 0 ) : -1;
			bridge.QuickCapture = isQuick;
		}

		try
		{
			if ( bridge is null )
			{
				envmap.RenderCubemap();
				MarkCaptured( envmap );
				SetQuick( envmap, false );
				Captures++;
			}
			else
			{
				envmap.StartScheduledCapture( target, bridge, complete => completed.Enqueue( (envmap, target, isQuick, complete) ) );
			}
		}
		catch
		{
			envmap.FinishScheduledCapture( target, complete: false );
			throw;
		}
		finally
		{
			if ( bridge is not null )
			{
				bridge.SpreadCaptureMs = -1;
				bridge.QuickCapture = false;
			}
		}

		var ms = (float)System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
		lastCost = ms;
		credit -= ms;
		CaptureMs += ms;
	}
}
