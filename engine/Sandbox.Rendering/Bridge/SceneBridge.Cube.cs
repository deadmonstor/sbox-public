using Borealis.Backend;
using Vk = Borealis.Gpu;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// Cube captures on Borealis.Gpu: environment map probes, realtime and baked.
/// </summary>
internal sealed partial class SceneBridge
{
	/// <summary>
	/// The six faces cube captures render with, each a render system of its own, shared by every capture: a probe's camera is
	/// new for each capture, and six render systems made for each would cost more than the capture.
	/// </summary>
	readonly CameraState[] captureFaces = new CameraState[6];

	/// <summary>
	/// The sun cascades the faces draw into in turn, rather than a set each: a face reads its cascades only in its own frame, and
	/// six sets were six times the driver allocations (2-3 ms each) in the first frames each face renders after a load.
	/// </summary>
	Borealis.Shadows.SharedShadowTargets captureShadows;

	/// <summary>The face target, copy and filter of captures of each size.</summary>
	readonly Dictionary<int, CubeCapture> cubeCaptures = new();
	readonly Dictionary<int, CubeCapture> immediateCubeCaptures = new();

	internal bool CanEnqueueCapture => spreadCameras.Count != 0 || Array.IndexOf( spreadCameraPool, null ) >= 0;

	/// <summary>
	/// A cube capture (an envmap probe) on the Borealis.Gpu device, as native's six face views
	/// (<c>CCameraRenderer::RenderToCubeTexture</c>): mip 0 cleared to red, then six 90-degree faces of the camera's view, each
	/// a Borealis frame of its own (<see cref="RenderView.Capture"/>, exposure 1, no stages) copied into its slice as it
	/// finishes, so later faces see the earlier ones; then <c>CubemapRendering</c>'s filter at the quality it was made with.
	/// The cube is the engine texture's capture (<see cref="MirrorContent.CaptureCube"/>), which probes draw with. Its faces submit
	/// lists of their own, so a capture asked for inside a render block or one of our frames renders the same way, before what
	/// the block records. A camera with stage hooks of its own (the DDGI bake's) gets its after-transparent stage once each
	/// face is in its slice (<see cref="RunCaptureFaceStages"/>); no work after the faces runs other than the filter.
	/// </summary>
	public void RenderToCube( SceneCamera camera, Texture cube, in ViewSetup setup, CubemapRendering.GGXFilterType? filter = null )
	{
		if ( cube is null || Gpu is null || MirrorContent.Gpu is not { } device || !camera.World.IsValid() )
		{
			setup.CubeCaptured?.Invoke( false );
			return;
		}

		var hooked = camera.OnRenderStageHook is not null;
		if ( cube.Depth != 6 ) throw new Exception( "Expected a texture with 6 depth slices for RenderToCubeTexture" );

		var size = cube.Width;
		if ( size <= 0 || MirrorContent.CaptureCube( cube ) is not { } target )
		{
			setup.CubeCaptured?.Invoke( false );
			return;
		}

		// Captures run first in the engine's frame: its device frame starts before the faces record, not inside one
		Gpu.FollowFrame();

		var spreads = SpreadCaptureMs >= 0 && !hooked;
		if ( spreads && spreadCameras.Count == 0 && SpreadCameraMade() is null )
		{
			setup.CubeCaptured?.Invoke( false );
			return;
		}

		camera.OnPreRender( new Vector2( size, size ) );
		var view = setup;

		// An explicit immediate capture must not consume or overwrite the face targets of scheduled work.
		var captures = !spreads && CaptureSpread ? immediateCubeCaptures : cubeCaptures;
		if ( !captures.TryGetValue( size, out var capture ) ) captures[size] = new CubeCapture( device, size );
		var quality = capture.CanFilter ? (int?)filter : null;

		// The envmap scheduler's: faces while its time lasts, the rest in later frames, the cube keeping its last capture meanwhile.
		// With the faces left for the frame's drawing (FacesInDrawing) none renders here
		if ( spreads )
		{
			// The camera the spread capture renders from, one of a few kept for every spread capture: made only on the main
			// thread, and its faces may render on the render thread
			var copy = spreadCameras.Pop();
			copy.ZNear = camera.ZNear;
			copy.ZFar = camera.ZFar;
			copy.Position = camera.Position;
			copy.Rotation = camera.Rotation;
			copy.World = camera.World;
			copy.ExcludeTags.SetFrom( camera.ExcludeTags );
			queuedSpreads.Enqueue( new SpreadCapture( copy, target, capture, view, quality, size, QuickCapture ) );
			return;
		}

		// While a loaded scene waits behind its screen for these (BorealisGpuRenderBackend.Revealing), captures run back to back:
		// their faces record on workers, as spread faces do once the screen has gone
		var parallel = !hooked && BorealisGpuRenderBackend.Revealing is not null;
		capture.Render( target, ( i, faceTarget ) => RenderCaptureFace( device, camera, view, size, i, faceTarget, target, parallel ), quality,
			hooked ? ( i, faceTarget ) => RunCaptureFaceStages( camera, i, faceTarget ) : null );
		setup.CubeCaptured?.Invoke( true );
	}

	// The engine's drawing on a capture face, for a camera's stages (RunCaptureFaceStages)
	BorealisGpuFrame captureFrame;
	BorealisGpuView captureView;

	/// <summary>
	/// A capture camera's stages on face <paramref name="i"/>, once it's in the cube's slice: its after-transparent stage in a
	/// block on the face's frame (its colour and depth, its view constants), as native runs a cube face's stages in its view.
	/// The DDGI bake's hook copies each face's depth (<see cref="Graphics.DepthTexture"/>) and integrates the probe after the
	/// sixth, which reads the whole cube.
	/// </summary>
	void RunCaptureFaceStages( SceneCamera camera, int i, ViewTarget faceTarget )
	{
		if ( RenderBackend.Default is not BorealisGpuRenderBackend backend || captureFaces[i] is not { } state ) return;

		var frame = captureFrame ??= new BorealisGpuFrame( backend );
		var view = captureView ??= new BorealisGpuView( backend );
		frame.Adopt( faceTarget, state.System.Frame.Constants );
		var face = state.View;
		view.Viewport = face.Viewport;
		view.SrgbWrite = false;
		view.PostProcessEnabled = false;
		view.LayerType = SceneLayerType.Translucent;
		view.RenderSceneObject = null;
		view.SetCamera( face );
		view.CubeFace = i;
		// The face's plan: only AfterTransparent runs on a cube face
		var plan = frame.Plan ??= new StagePlan();
		plan.ResolveCubeFace( camera );
		var outerPlan = camera.StagePlan;
		camera.StagePlan = plan;
		try
		{
			using ( frame.Begin( view ) )
			{
				foreach ( ref readonly var step in plan.FrameSteps )
					if ( step.Runs ) RunStage( camera, step.Stage );
			}
		}
		finally
		{
			camera.StagePlan = outerPlan;
			view.CubeFace = -1;
			frame.Release();
		}
	}

	/// <summary>
	/// Set by the envmap scheduler around a capture it starts: spread it over frames, rendering faces for this many
	/// milliseconds now (at least one) and the rest when it continues (<see cref="ContinueSpreadCapture"/>). Negative: whole now.
	/// </summary>
	internal double SpreadCaptureMs { get; set; } = -1;

	/// <summary>
	/// Set by the envmap scheduler around a probe's first capture: its faces leave out what's smaller than
	/// <see cref="QuickSizeCull"/> of the face and the sun's shadows, for a cube that's there sooner, refined by a full capture
	/// later. Only spread captures are quick.
	/// </summary>
	internal bool QuickCapture { get; set; }

	/// <summary>
	/// The screen size, as a fraction of a quick capture's face (<see cref="RenderView.SizeCullThreshold"/>), below which its
	/// faces leave an object out: 3%, four texels of a 128-texel face, against the 0.25% every other view culls at.
	/// </summary>
	internal static float QuickSizeCull { get; set; } = 0.03f;

	/// <summary>A capture spread over frames: a copy of its camera, its cube, whether it's quick and the next face to render.</summary>
	sealed record SpreadCapture( SceneCamera Camera, GpuTexture Target, CubeCapture Capture, ViewSetup View, int? Filter, int Size, bool Quick )
	{
		public int Next { get; set; }
	}

	// The spread capture whose faces render now, and those waiting behind it in the order they started: one at a time, as
	// captures of a size share their face targets
	SpreadCapture spread;
	readonly Queue<SpreadCapture> queuedSpreads = new();

	// The spread captures' cameras not in use (RenderToCube), and the delegate their faces render through, which reads the capture
	readonly Stack<SceneCamera> spreadCameras = new( MaxSpreadCaptures );
	Action<int, ViewTarget> renderSpreadFace;

	/// <summary>The most spread captures under way and waiting at once: each holds a camera of its own.</summary>
	const int MaxSpreadCaptures = 8;

	// Every spread capture camera made, kept until shutdown
	readonly SceneCamera[] spreadCameraPool = new SceneCamera[MaxSpreadCaptures];

	/// <summary>A new spread capture camera, free for a capture, or null when <see cref="MaxSpreadCaptures"/> are made.</summary>
	SceneCamera SpreadCameraMade()
	{
		var i = Array.IndexOf( spreadCameraPool, null );
		if ( i < 0 ) return null;
		spreadCameraPool[i] = new SceneCamera( "Spread cube capture" ) { FieldOfView = 90 };
		spreadCameras.Push( spreadCameraPool[i] );
		return spreadCameraPool[i];
	}

	/// <summary>Whether a capture is spread over frames and not finished.</summary>
	internal bool CaptureSpread => spread is not null || queuedSpreads.Count > 0;

	/// <summary>The faces the spread captures still have to render: the one under way's and those waiting.</summary>
	internal int QueuedFaces => (spread is null ? 0 : 6 - spread.Next) + 6 * queuedSpreads.Count;

	/// <summary>
	/// Milliseconds a spread capture's face takes, as the last ones took on average: for the scheduler, to start as many
	/// captures as its time fits.
	/// </summary>
	internal double FaceMs { get; private set; } = 3;

	/// <summary>
	/// Whether a spread capture's faces wait for the game window's drawing (<see cref="DrawCaptures"/>, on the render thread
	/// when the frame is handed to it) rather than rendering where the capture starts or continues. Set by the envmap scheduler.
	/// </summary>
	internal bool FacesInDrawing { get; set; }

	/// <summary>
	/// Milliseconds of the spread capture's faces the next drawing renders (<see cref="DrawCaptures"/>; at least one face when
	/// above zero). Set by the envmap scheduler, on the main thread, for the frame it hands over.
	/// </summary>
	internal double DrawingBudgetMs { get; set; }

	// Milliseconds the drawings spent on faces since the scheduler last took them (TakeDrawnMs)
	double drawnMs;

	/// <summary>Milliseconds the drawings spent on faces since this was last called, on the main thread after the render thread's join.</summary>
	internal double TakeDrawnMs()
	{
		var ms = drawnMs;
		drawnMs = 0;
		return ms;
	}

	/// <inheritdoc/>
	public void DrawCaptures()
	{
		var budget = DrawingBudgetMs;
		DrawingBudgetMs = 0;
		if ( !CaptureSpread || budget <= 0 ) return;

		// A face that throws drops its capture, not the window's frame drawn after it
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			ContinueSpreadCapture( budget );
		}
		catch ( Exception e ) when ( e is not Borealis.Gpu.GpuException { IsDeviceLost: true } )
		{
			if ( spread is not null ) EndSpreadCapture();
			if ( !warnedDrawnCapture )
			{
				warnedDrawnCapture = true;
				Log.Warning( e, $"Borealis.Gpu: an envmap capture's face threw in the frame's drawing, so the capture was dropped: {e.Message}" );
			}
		}

		drawnMs += System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
	}

	bool warnedDrawnCapture;

	const int CaptureTimingSlots = 8;
	Vk.TimestampQueries captureTimings;
	readonly (Vk.SyncPoint Point, int Work)[] timedWork = new (Vk.SyncPoint, int)[CaptureTimingSlots];
	int captureTimingCursor;
	double gpuFaceMs, gpuFilterMs, filterMs;
	ulong captureBudgetFrame = ulong.MaxValue;
	double predictedGpuSpent;
	bool spentProgressAllowance;

	int BeginCaptureTiming()
	{
		if ( MirrorContent.Gpu?.Gpu is not { } device ) return -1;
		int bits = device.TimestampValidBits( Vk.QueueType.Graphics );
		if ( bits <= 0 ) return -1;
		ulong mask = ulong.MaxValue >> (64 - bits);
		captureTimings ??= device.CreateTimestamps( CaptureTimingSlots * 2 );
		Span<ulong> ticks = stackalloc ulong[2];
		for ( int i = 0; i < CaptureTimingSlots; i++ )
		{
			var (point, work) = timedWork[i];
			if ( !point.IsValid || !device.IsComplete( point ) || !captureTimings.TryRead( i * 2, ticks ) ) continue;
			var ms = ((ticks[1] - ticks[0]) & mask) * (double)device.Capabilities.TimestampPeriod / 1_000_000d;
			if ( work < 0 ) gpuFilterMs = gpuFilterMs == 0 ? ms : gpuFilterMs + (ms - gpuFilterMs) * 0.2;
			else if ( work > 0 ) gpuFaceMs = gpuFaceMs == 0 ? ms / work : gpuFaceMs + (ms / work - gpuFaceMs) * 0.2;
			timedWork[i] = default;
		}

		int slot = captureTimingCursor;
		if ( timedWork[slot].Point.IsValid ) return -1;
		captureTimingCursor = (slot + 1) % CaptureTimingSlots;
		var list = device.BeginCommandList( Vk.QueueType.Graphics, "Envmap timing start" );
		list.ResetTimestamps( captureTimings, slot * 2, 2 );
		list.WriteTimestamp( captureTimings, slot * 2 );
		device.SubmitLater( list );
		return slot;
	}

	void EndCaptureTiming( int slot, int work )
	{
		if ( slot < 0 || MirrorContent.Gpu?.Gpu is not { } device ) return;
		var list = device.BeginCommandList( Vk.QueueType.Graphics, "Envmap timing end" );
		list.WriteTimestamp( captureTimings, slot * 2 + 1 );
		timedWork[slot] = (device.SubmitLater( list ), work);
	}

	/// <summary>
	/// Render the spread captures' next faces for up to <paramref name="ms"/> milliseconds (at least one), in the order they
	/// started; once one has all six, copy them into its cube and filter it, and go on to the next while time is left. Its
	/// milliseconds.
	/// </summary>
	internal double ContinueSpreadCapture( double ms )
	{
		if ( !CaptureSpread || MirrorContent.Gpu is null ) return 0;
		if ( ms <= 0 ) return 0;
		var frame = Application.FrameCount;
		if ( captureBudgetFrame != frame )
		{
			captureBudgetFrame = frame;
			predictedGpuSpent = 0;
			spentProgressAllowance = false;
		}
		if ( spentProgressAllowance && predictedGpuSpent >= ms ) return 0;

		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		Gpu?.FollowFrame();
		renderSpreadFace ??= RenderSpreadFace;
		try
		{
			ContinueSpreadCaptures( start, ms );
		}
		finally
		{
			FinishLeftFace();
		}

		return System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
	}

	/// <summary>
	/// Whether a quick capture's faces overlap (on): each face's frame is left to finish after its workers
	/// (<see cref="RenderSystem.FinishesWhenAsked"/>) while the next face prepares and records, and is finished once the next
	/// has begun, so the faces still reach the GPU in order. Only quick captures: they draw no shadows, and a face whose
	/// cascades the face before it hasn't submitted draws its own.
	/// </summary>
	internal static bool OverlapQuickFaces { get; set; } = true;

	// The face whose frame was left to finish after its workers (OverlapQuickFaces), until the next face has begun
	RenderSystem leftFace;

	void FinishLeftFace()
	{
		var face = leftFace;
		leftFace = null;
		face?.FinishLeft();
	}

	void ContinueSpreadCaptures( long start, double ms )
	{
		while ( spread is not null || queuedSpreads.TryDequeue( out spread ) )
		{
			var s = spread;
			if ( !s.Target.IsValid || !s.Camera.World.IsValid() )
			{
				EndSpreadCapture();
				continue;
			}

			// Grant minimum progress once per app frame, including when several scenes call the scheduler.
			var nextCpu = s.Next < 6 ? FaceMs : filterMs;
			var nextGpu = s.Next < 6 ? gpuFaceMs : gpuFilterMs;
			if ( spentProgressAllowance && (System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds + nextCpu > ms || predictedGpuSpent + nextGpu > ms) ) break;
			s.Camera.OnPreRender( new Vector2( s.Size, s.Size ) );
			int timing = s.Next < 6 ? BeginCaptureTiming() : -1;
			int initialFace = s.Next;
			while ( s.Next < 6 )
			{
				var faceStart = System.Diagnostics.Stopwatch.GetTimestamp();
				s.Capture.RenderFace( s.Next, renderSpreadFace );
				s.Next++;
				spentProgressAllowance = true;
				predictedGpuSpent += gpuFaceMs;
				FaceMs += (System.Diagnostics.Stopwatch.GetElapsedTime( faceStart ).TotalMilliseconds - FaceMs) * 0.1;
				if ( System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds + FaceMs > ms || predictedGpuSpent + gpuFaceMs > ms ) break;
			}
			if ( timing >= 0 ) FinishLeftFace();
			EndCaptureTiming( timing, s.Next - initialFace );

			if ( s.Next < 6 ) break;
			// Save an expensive filter for the next frame when the face consumed this frame's slack.
			if ( initialFace != 6 && (System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds + filterMs > ms || predictedGpuSpent + gpuFilterMs > ms) ) break;
			FinishLeftFace();
			var filterStart = System.Diagnostics.Stopwatch.GetTimestamp();
			var filterTiming = BeginCaptureTiming();
			s.Capture.FinishFaces( s.Target, s.Filter );
			EndCaptureTiming( filterTiming, -1 );
			var cost = System.Diagnostics.Stopwatch.GetElapsedTime( filterStart ).TotalMilliseconds;
			filterMs = filterMs == 0 ? cost : filterMs + (cost - filterMs) * 0.2;
			predictedGpuSpent += gpuFilterMs;
			spentProgressAllowance = true;
			EndSpreadCapture( complete: true );
		}
	}

	void RenderSpreadFace( int i, ViewTarget faceTarget )
	{
		var s = spread;
		RenderCaptureFace( MirrorContent.Gpu, s.Camera, s.View, s.Size, i, faceTarget, s.Target, parallel: FacesInDrawing, quick: s.Quick );
	}

	// The spread capture is done: its camera keeps no world alive meanwhile, and waits for the next
	void EndSpreadCapture( bool complete = false )
	{
		spread.Camera.World = null;
		spreadCameras.Push( spread.Camera );
		var completion = spread.View.CubeCaptured;
		spread = null;
		completion?.Invoke( complete );
	}

	void CancelCaptures( SceneWorld world )
	{
		if ( captureWorld == world )
		{
			FinishLeftFace();
			FreeCaptureFaces( null );
		}

		if ( spread?.Camera.World == world ) EndSpreadCapture();
		for ( int i = queuedSpreads.Count; i > 0; i-- )
		{
			var capture = queuedSpreads.Dequeue();
			if ( capture.Camera.World != world ) queuedSpreads.Enqueue( capture );
			else
			{
				capture.Camera.World = null;
				spreadCameras.Push( capture.Camera );
				capture.View.CubeCaptured?.Invoke( false );
			}
		}
	}

	/// <summary>One face of a capture: the camera's view turned to it, 90 degrees, no UI, into <paramref name="faceTarget"/>.</summary>
	void RenderCaptureFace( BackendDevice device, SceneCamera camera, ViewSetup view, int size, int i, ViewTarget faceTarget, GpuTexture destination, bool parallel = false, bool quick = false )
	{
		var face = view;
		face.Transform = new Transform( camera.Position, camera.Rotation * SceneCamera.CubeRotations[i] );
		face.FieldOfView = 90;
		face.EnableUI = false;

		// Recorded on this thread, as the lab's captures are: a face is a small frame, and six back to back in one engine
		// frame gain nothing from workers. A face of a capture spread over the window's drawings (FacesInDrawing) is one or two
		// a frame, on the thread drawing the window, and records on workers as the window's frame does
		// The faces' render systems draw one world: what they keep from a frame (lists, plans, tables) is that world's, and kept
		// across a map change (KeepCaptures) it would point at the last map's freed buffers
		if ( captureWorld != camera.World )
		{
			FinishLeftFace();
			FreeCaptureFaces( camera.World );
		}
		var made = captureFaces[i] is null;
		using var zone = (made ? Borealis.Zones.CaptureFaceMade : Borealis.Zones.CaptureFace).Start();
		var state = captureFaces[i] ??= new CameraState( camera );
		state.System.ShadowMaps.Shared = captureShadows ??= new Borealis.Shadows.SharedShadowTargets();

		// A face draws once a capture, and the world changes between: resident lists kept for it would be made again almost every
		// time (from scratch in its first frames after a load, tens of milliseconds a face)
		state.System.KeepsResidentLists = false;
		state.System.ParallelRecording = parallel && RenderSystem.ParallelRecordingDefault;
		lastCaptureFace = Application.FrameCount;
		lastCaptureFaceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		state.Camera.SetTarget( camera );
		// What preparing the world loads (a map's textures and lightmaps at the first capture after a load) written with the face's
		// submission rather than each submitted and waited for
		WorldRender render;
		CameraState prepared;
		using ( device.Gpu.DeferUploads() )
			(render, prepared) = Prepare( camera, face, new Vector2( size, size ), state );
		prepared.View.Capture = true;
		prepared.View.HostCubeFace = i;
		prepared.View.RefractionHistoryKey = destination;
		prepared.View.ToneMapScalar = 1;
		if ( quick ) prepared.View.SizeCullThreshold = QuickSizeCull;
		prepared.System.Shadows = !quick;
		// A quick face overlapping the next (OverlapQuickFaces) is left to finish once the next has begun: the one before it
		// finishes now
		var overlaps = quick && parallel && OverlapQuickFaces && state.System.ParallelRecording;
		state.System.FinishesWhenAsked = overlaps;
		using ( new Drawing( this, prepared ) )
			prepared.System.Render( render.World, prepared.View, faceTarget, null );
		FinishLeftFace();
		if ( overlaps && state.System.IsUnfinished ) leftFace = state.System;
	}

	/// <summary>Free the capture faces and their copies and filters.</summary>
	// The engine frame a capture last rendered a face in, for freeing the faces' systems once captures stop
	ulong lastCaptureFace;
	long lastCaptureFaceTicks;

	// The world the capture faces' render systems last drew
	SceneWorld captureWorld;

	/// <summary>The world the capture faces' render systems were made for, or null with none made. For tests.</summary>
	internal SceneWorld CaptureFacesWorld => captureFaces[0] is null ? null : captureWorld;

	void FreeCaptureFaces( SceneWorld world )
	{
		captureWorld = world;
		for ( int i = 0; i < captureFaces.Length; i++ )
		{
			captureFaces[i]?.Dispose();
			captureFaces[i] = null;
		}

		captureShadows?.Dispose();
		captureShadows = null;
	}

	/// <summary>
	/// Captures are still to come (the scene has envmap probes): the capture faces stay made rather than being freed as idle,
	/// so the next capture doesn't make their render systems and targets again (the driver's allocations, a few milliseconds a
	/// face).
	/// </summary>
	internal void KeepCaptures()
	{
		if ( lastCaptureFace == 0 ) return;
		lastCaptureFace = Application.FrameCount;
		lastCaptureFaceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
	}

	/// <summary>Release the capture faces' render systems and targets once they go idle.</summary>
	void FreeIdleCaptures( ulong frame )
	{
		if ( CaptureSpread || lastCaptureFace == 0 || !CaptureIdlePolicy.Expired( frame, lastCaptureFace, lastCaptureFaceTicks ) ) return;
		lastCaptureFace = 0;
		FreeCaptureFaces( null );
		foreach ( var (_, capture) in cubeCaptures ) capture.Dispose();
		cubeCaptures.Clear();
		foreach ( var (_, capture) in immediateCubeCaptures ) capture.Dispose();
		immediateCubeCaptures.Clear();
		FreeCaptureStages();
	}

	void FreeCaptureStages()
	{
		captureFrame?.Dispose();
		captureFrame = null;
		captureView?.Dispose();
		captureView = null;
	}

	void ShutdownCaptures()
	{
		spread = null;
		queuedSpreads.Clear();
		spreadCameras.Clear();
		for ( int i = 0; i < spreadCameraPool.Length; i++ )
		{
			spreadCameraPool[i]?.Dispose();
			spreadCameraPool[i] = null;
		}
		FreeCaptureFaces( null );
		foreach ( var (_, capture) in cubeCaptures ) capture.Dispose();
		cubeCaptures.Clear();
		foreach ( var (_, capture) in immediateCubeCaptures ) capture.Dispose();
		immediateCubeCaptures.Clear();
		captureTimings?.Dispose();
		captureTimings = null;
		FreeCaptureStages();
	}
}
