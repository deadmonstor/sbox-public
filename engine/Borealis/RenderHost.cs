namespace Borealis;

/// <summary>
/// What the application running Borealis supplies: its settings, and where frame diagnostics go. The defaults suit an
/// application with no settings UI or profiler. s&amp;box installs one backed by its convars and dev tools (Sandbox.Rendering).
/// </summary>
public class RenderHost
{
	static RenderHost current = new();

	// The host of the render system whose work this thread is doing (Rendering)
	[ThreadStatic] static RenderHost rendering;

	/// <summary>
	/// The host new render systems are made under. Set it before rendering. While a render system renders, on the threads
	/// doing its work, it's that system's host, whatever was set since it was made.
	/// </summary>
	public static RenderHost Current
	{
		get => rendering ?? current;
		set => current = value;
	}

	/// <summary>
	/// Until disposed, this thread works for a render system of <paramref name="host"/>'s: <see cref="Current"/> is it.
	/// </summary>
	internal static RenderingScope Rendering( RenderHost host )
	{
		var previous = rendering;
		rendering = host;
		return new RenderingScope( previous );
	}

	/// <summary>
	/// Puts back the host a thread worked for before <see cref="Rendering"/>.
	/// </summary>
	internal readonly struct RenderingScope( RenderHost previous ) : IDisposable
	{
		public void Dispose() => rendering = previous;
	}

	/// <summary>
	/// The graphics device to render with. A host that renders has to supply one.
	/// </summary>
	public virtual GpuDevice Device => throw new InvalidOperationException( "This RenderHost has no graphics device: set RenderHost.Current to one that does" );

	// Whether this host's type supplies a device (overrides Device), worked out on first use
	bool? suppliesDevice;

	/// <summary>
	/// <see cref="Device"/>, or null for a host that supplies none, such as the default host before anything renders and
	/// after it stops.
	/// </summary>
	internal GpuDevice DeviceIfAny => (suppliesDevice ??= GetType().GetProperty( nameof( Device ) )?.DeclaringType != typeof( RenderHost )) ? Device : null;

	/// <summary>
	/// Allow contact shadows and AO to run on the async compute queue beside graphics work.
	/// </summary>
	public virtual bool AsyncCompute => true;

	/// <summary>
	/// The application's frame. Views rendered in one frame share shadow maps, which re-render at most once a frame. By
	/// default, how many times <see cref="NextFrame"/> has been called.
	/// </summary>
	public virtual ulong FrameCount => frameCount;

	ulong frameCount;

	/// <summary>
	/// Start the next frame, for a host that doesn't count its own (<see cref="FrameCount"/>).
	/// </summary>
	public void NextFrame()
	{
		frameCount++;
		TrimScratch( FrameCount );
	}

	readonly HashSet<RenderSystem> scratchSystems = [];
	readonly List<RenderSystem> scratchScan = [];
	ulong lastScratchScan;
	bool scanningScratch;

	/// <summary>Register a renderer whose cached targets may need release when it goes idle.</summary>
	internal void NoteScratchUse( RenderSystem system )
	{
		lock ( scratchSystems ) scratchSystems.Add( system );
		TrimScratch( FrameCount );
	}

	/// <summary>Unregister the renderer before disposing its cached targets.</summary>
	internal void ForgetScratch( RenderSystem system )
	{
		lock ( scratchSystems ) scratchSystems.Remove( system );
	}

	void TrimScratch( ulong frame )
	{
		lock ( scratchSystems )
		{
			if ( scanningScratch || frame - lastScratchScan < 60 ) return;
			lastScratchScan = frame;
			if ( scratchSystems.Count == 0 ) return;
			scanningScratch = true;
			scratchScan.AddRange( scratchSystems );
		}

		try
		{
			foreach ( var system in scratchScan ) system.TrimIdleScratch( frame );
		}
		finally
		{
			lock ( scratchSystems )
			{
				scratchScan.Clear();
				scanningScratch = false;
			}
		}
	}

	/// <summary>
	/// The time shaders see this frame (<c>g_flTime</c>), in seconds. Null uses the device's clock.
	/// </summary>
	public virtual float? RenderTime => null;

	/// <summary>
	/// How shadows are budgeted and filtered.
	/// </summary>
	public virtual ShadowSettings Shadows { get; } = new();

	/// <summary>
	/// Screen-space shadows from the sun, on top of its shadow maps.
	/// </summary>
	public virtual bool ContactShadows => true;

	/// <summary>
	/// Volumetric fog, where a scene has it. Off, its passes don't run and scenes draw their other fog as they would without it.
	/// Read once a view.
	/// </summary>
	public virtual bool VolumetricFog => true;

	/// <summary>
	/// The volumetric fog's froxels across, down and deep (native's <c>volume_fog_width</c>, <c>_height</c> and <c>_depth</c>,
	/// which the fog quality sets); width and height are rounded down to its thread groups. Read once a view.
	/// </summary>
	public virtual Vector3Int VolumetricFogSize => Borealis.VolumetricFog.DefaultSize;

	/// <summary>
	/// Skip opaque meshes hidden by the depth prepass.
	/// </summary>
	public virtual bool OcclusionCulling => true;

	/// <summary>
	/// How aggregate fragments are occlusion culled.
	/// </summary>
	public virtual FragmentOcclusion FragmentOcclusion => FragmentOcclusion.Compact;

	/// <summary>
	/// What occlusion culling's debug view draws.
	/// </summary>
	public virtual OcclusionDebugView OcclusionDebugView => OcclusionDebugView.Off;

	/// <summary>
	/// Somewhere for occlusion culling's debug view to go, while <see cref="OcclusionDebugView"/> asks for one. Without one,
	/// there's no debug view.
	/// </summary>
	internal virtual OcclusionDebugOutput CreateOcclusionDebug() => null;

	/// <summary>
	/// How the early occlusion cull runs.
	/// </summary>
	public virtual OcclusionEarlyCull OcclusionEarlyCull => OcclusionEarlyCull.On;

	/// <summary>
	/// Keep culling against the depth and view from when the freeze started.
	/// </summary>
	public virtual bool OcclusionFrozen => false;

	/// <summary>
	/// How many times a freeze has started. A new freeze drops the last one's depth.
	/// </summary>
	public virtual int OcclusionFreezes => 0;

	/// <summary>
	/// Whether a profiler is recording CPU zones (<see cref="BeginZone"/>).
	/// </summary>
	public virtual bool ProfilesZones => false;

	/// <summary>
	/// Start a CPU profiler zone: a UTF-8 name that lives as long as the process, and an RGBA colour.
	/// </summary>
	public virtual void BeginZone( IntPtr name, uint color ) { }

	/// <summary>
	/// End the zone <see cref="BeginZone"/> started on this thread.
	/// </summary>
	public virtual void EndZone() { }

	/// <summary>
	/// Whether the next frame drawn into a window should describe itself (<see cref="PublishFramePlan"/>).
	/// </summary>
	public virtual bool WantsFramePlan => false;

	/// <summary>
	/// A frame's plan, with its timings, once it's submitted.
	/// </summary>
	public virtual void PublishFramePlan( FramePlan plan ) { }

	/// <summary>
	/// A frame of <paramref name="view"/> drawn into a window is being submitted at <paramref name="ticks"/>. Returns a tag
	/// that names its plan (<see cref="FramePlan.SubmitTag"/>), or 0.
	/// </summary>
	public virtual long Submitting( long ticks, RenderView view ) => 0;

	/// <summary>
	/// A view has been rendered, with these counts and timings.
	/// </summary>
	public virtual void Rendered( in RenderStats stats ) { }

	/// <summary>
	/// Borealis's debug views to draw. Read once a frame.
	/// </summary>
	public virtual DebugViews DebugViews => DebugViews.None;

	/// <summary>
	/// What a frame drawn into a window found while <see cref="DebugViews"/> had any on, for the host to label. The report is
	/// filled again next frame.
	/// </summary>
	public virtual void PublishDebugViews( DebugViewReport report ) { }
}
