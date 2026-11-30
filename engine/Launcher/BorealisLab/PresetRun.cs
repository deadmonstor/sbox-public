using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Sdl;
using GpuDevice = Borealis.Gpu.Device;

namespace Sandbox.BorealisLab;

/// <summary>
/// Lab presets (<see cref="LabPresets"/>) through Borealis on a Borealis.Gpu device of its own, with content Borealis.Source2
/// reads (<see cref="BackendLabContent"/>): one in a window, or captures of one or more into a texture, each read back and
/// saved, and with <c>-golden-truth</c> checked against Borealis's approved images. The engine is up beside it for posing
/// and for models made in code.
/// </summary>
internal static class PresetRun
{
	/// <summary>
	/// The presets the command line names: <c>-presets "A;B"</c>, <c>-suite core</c>, or <c>-preset "Name"</c>, which
	/// defaults to Sun Shadows. Returns null for an invalid selection.
	/// </summary>
	public static (string Name, LabPreset Preset)[] Selected()
	{
		string[] names = Args.String( "-suite" ) is { } suite
			? suite.Equals( "core", StringComparison.OrdinalIgnoreCase ) ? LabPresets.Core : [suite]
			: Args.String( "-presets" ) is { } list
				? list.Split( ';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries )
				: [Args.String( "-preset" ) ?? "Sun Shadows"];

		if ( names.Length == 0 )
		{
			Console.Error.WriteLine( "No presets named." );
			return null;
		}
		var selected = names.Select( name => (Name: name, Preset: LabPresets.Find( name )) ).ToArray();
		if ( selected.FirstOrDefault( x => x.Preset is null ) is { Name: { } unknown } )
		{
			Console.Error.WriteLine( $"No BorealisLab preset called '{unknown}'." );
			return null;
		}

		if ( !Args.Has( "-shard" ) ) return selected;
		if ( Capturing && Args.String( "-shard" )?.Split( '/' ) is [var a, var b] && int.TryParse( a, out var shard ) && int.TryParse( b, out var shards ) && shard >= 1 && shard <= shards )
			return selected.Where( ( _, i ) => i % shards == shard - 1 ).ToArray();
		Console.Error.WriteLine( "-shard requires capture mode and a valid 1-based i/n." );
		return null;
	}

	/// <summary>
	/// Whether a capture run, rather than a window: <c>-capture</c>, <c>-out</c> or <c>-golden-truth</c>.
	/// </summary>
	public static bool Capturing => Args.Has( "-capture" ) || Args.Has( "-out" ) || GoldenTruthRun.Enabled;

	public static int Run( Source2Backend backend, (string Name, LabPreset Preset)[] presets )
	{
		static int Positive( string flag, int fallback )
			=> Args.Has( flag ) ? int.TryParse( Args.String( flag ), out var value ) && value > 0 ? value : 0 : fallback;
		var width = Positive( "-width", 640 );
		var height = Positive( "-height", 360 );
		var captureFrame = Positive( "-capture-frame", 10 );
		var samples = Positive( "-msaa", 1 );
		if ( width == 0 || height == 0 || captureFrame == 0 || samples is not (1 or 2 or 4 or 8) )
		{
			Console.Error.WriteLine( "-width, -height and -capture-frame must be positive integers; -msaa must be 1, 2, 4 or 8." );
			return 2;
		}

		if ( !Capturing ) return Window( backend, presets[0].Preset, width, height );

		// Lavapipe loses the blue of lit surfaces in single-sample targets; multisampled ones are right
		if ( GoldenTruthRun.Device == "Lavapipe" && samples == 1 )
			Log.Warning( "Borealis Lab: on Lavapipe, single-sample targets lose the blue of lit surfaces; capture with -msaa 4 (docs/reference/borealis-host.md)" );

		var single = Args.String( "-capture" );
		var folder = System.IO.Path.GetFullPath( Args.String( "-out" ) ?? System.IO.Path.Combine( Environment.CurrentDirectory, "screenshots", "borealislab" ) );
		System.IO.Directory.CreateDirectory( folder );
		if ( presets.Length == 0 )
		{
			System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "results.txt" ), "\nEmpty shard: no presets assigned.\n" );
			return 0;
		}

		var results = new List<(string Name, bool Passed, string Text)>();
		using ( var gpu = GpuDevice.Create( new DeviceOptions { ApplicationName = "Borealis Lab", Validation = GoldenTruthRun.ValidationRequested, SynchronizationValidation = Args.Has( "-sync-validation" ), Presentation = false, Message = Message } ) )
		using ( var device = new BackendDevice( gpu ) )
		{
			GoldenTruthRun.Adapter = gpu.Adapter.Name;
			if ( gpu.ValidationEnabled ) GoldenTruthRun.ValidationLayer();

			// Render tests check shading, not the subpixel changes caused by generated levels.
			if ( GoldenTruthRun.Enabled ) device.GeneratedLods = false;

			// Don't skip unfinished pipelines or move casters into the cached far cascade on a wall clock.
			gpu.SkipDrawsUntilReady = false;
			Borealis.Shadows.SettledCasters.Reset();
			Borealis.Shadows.SettledCasters.Seconds = float.PositiveInfinity;
			Borealis.Shadows.SettledCasters.RestlessSeconds = float.PositiveInfinity;
			backend.Phase( $"Borealis.Gpu device ({gpu.Adapter.Name})" );
			var previousHost = RenderHost.Current;
			RenderHost.Current = new BackendRenderHost( device );
			try
			{
				using var content = new BackendLabContent( device );
				Results( backend, presets, width, height, samples, captureFrame, single, folder, results, device, content );
			}
			finally
			{
				gpu.WaitIdle();
				RenderHost.Current = previousHost;
			}
		}

		if ( !GoldenTruthRun.Finish() ) results.Add( ("(validation)", false, "validation was unavailable or reported errors") );

		var table = string.Join( "\n", results.Select( x => $"{x.Name,-28} {x.Text}" ) );
		var failed = results.Count( x => !x.Passed );
		var summary = $"{table}\n\n{(failed == 0 ? "All passed." : $"{failed} of {results.Count} failed.")}";
		Log.Info( $"Borealis Lab:\n{summary}" );
		Console.WriteLine( summary );

		if ( presets.Length > 1 || single is null )
			System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "results.txt" ), summary + "\n" );

		GoldenTruthRun.CompleteUpdates( failed == 0 );
		return failed == 0 ? 0 : 1;
	}

	static void Results( Source2Backend backend, (string Name, LabPreset Preset)[] presets, int width, int height, int samples, int captureFrame, string single, string folder, List<(string Name, bool Passed, string Text)> results, BackendDevice device, BackendLabContent content )
	{
		foreach ( var (name, preset) in presets )
		{
			try
			{
				var path = single is not null && presets.Length == 1 ? System.IO.Path.GetFullPath( single ) : System.IO.Path.Combine( folder, GoldenTruthRun.ImageName( name ) );
				System.IO.Directory.CreateDirectory( System.IO.Path.GetDirectoryName( path ) );
				System.IO.File.Delete( path );
				Capture( backend, device, content, preset, width, height, samples, captureFrame, path );
				var result = GoldenTruthRun.Enabled ? GoldenTruthRun.Check( preset.Name, path ) : new GoldenTruthRun.Result( true, $"captured to {path}" );
				results.Add( (name, result.Passed, result.Text) );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Borealis Lab: {name} failed: {e.Message}" );
				results.Add( (name, false, $"threw {e.GetType().Name}: {e.Message}") );
			}
		}
	}

	/// <summary>
	/// A Borealis.Gpu device's messages: warnings and errors to the log, and validation's to the golden truth check.
	/// </summary>
	static void Message( DeviceMessage m )
	{
		if ( m.Severity < MessageSeverity.Warning ) return;
		var text = $"Borealis.Gpu: {m.Severity} {m.Id}: {m.Text}";
		Log.Warning( text );
		if ( m.Severity == MessageSeverity.Error || m.Text.Contains( "Validation", StringComparison.OrdinalIgnoreCase ) ) GoldenTruthRun.Validation( text );
	}

	/// <summary>
	/// Render <paramref name="captureFrame"/> frames of the preset into a texture, with a fresh renderer and world, and
	/// save the last, resolved when it's multisampled. The lights stay where they start, so the frame is repeatable.
	/// </summary>
	static void Capture( Source2Backend backend, BackendDevice device, BackendLabContent content, LabPreset preset, int width, int height, int samples, int captureFrame, string path )
	{
		var lab = LabWorld.Build( preset, content );
		var view = NewView( lab, width, height );
		var renderer = new RenderSystem { ParallelRecording = false };

		// The formats a window's frame is drawn in before it's copied to the swap chain, so a capture sees what a window shows
		var target = ViewTarget.Create( new Vector2Int( width, height ), samples, TextureFormat.RGBA16161616F, renderer.DepthFormat, "Borealis Lab" );
		backend.Phase( $"{preset.Name}: scene" );

		try
		{
			for ( var frame = 1; frame <= captureFrame; frame++ )
			{
				backend.BeginFrame();
				device.BeginFrame();
				RenderHost.Current.NextFrame();
				view.Time = (frame - 1) / 60f;
				renderer.Render( lab.World, view, target );
				backend.EndFrame();
			}

			Source2Backend.SavePng( ModelParity.ReadBack( device, target, width, height ), width, height, path );
			backend.Phase( $"{preset.Name}: {captureFrame} frames, captured to {path}" );
			Log.Info( $"Borealis Lab: {preset.Name}: {renderer.Stats}" );
		}
		finally
		{
			// The GPU may still be reading what's about to be freed
			device.Gpu.WaitIdle();
			target.Dispose();
			renderer.Dispose();
		}
	}

	/// <summary>
	/// The preset in a resizable window, its lights circling, until it's closed or <c>-frames N</c> have been drawn.
	/// </summary>
	static int Window( Source2Backend backend, LabPreset preset, int width, int height )
	{
		using var window = new SdlWindow( new SdlWindowOptions { Title = $"Borealis Lab - {preset.Name}", Width = width, Height = height } );
		using var gpu = GpuDevice.Create( new DeviceOptions { ApplicationName = "Borealis Lab", Validation = Args.Has( "-validation" ), InstanceExtensions = Sdl.VulkanInstanceExtensions, Message = Message } );
		var (clientWidth, clientHeight) = window.PixelSize;
		using var swapChain = gpu.CreateSwapChain( new SwapChainInfo
		{
			Surface = SurfaceSource.Custom( window.CreateVulkanSurface ),
			Width = clientWidth,
			Height = clientHeight,
			PresentMode = Args.Has( "-novsync" ) ? PresentMode.Immediate : PresentMode.Fifo,
		} );

		using var device = new BackendDevice( gpu );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( device );
		using var content = new BackendLabContent( device );
		var lab = LabWorld.Build( preset, content );
		var view = NewView( lab, clientWidth, clientHeight );
		var renderer = new RenderSystem();
		var target = ViewTarget.Create( new Vector2Int( clientWidth, clientHeight ), 1, TextureFormat.RGBA16161616F, renderer.DepthFormat, "Borealis Lab" );
		backend.Phase( "Scene and window" );

		var frames = Args.Int( "-frames", 0 );
		var frameTimes = new double[frames > 1 ? frames - 1 : 4096];
		var measured = 0;
		Span<char> csvLine = stackalloc char[256];

		// -cut-seconds S: a camera cut every S seconds, between the preset's view and one looking away from it, so shadows
		// leave the view and come back new once they're evicted (2 s). -frame-log path: each frame's time and shadow work
		var cutSeconds = Args.Float( "-cut-seconds", 0 );
		var nextCut = cutSeconds > 0 ? RealTime.Now + cutSeconds : double.MaxValue;
		var lookingAway = false;
		var cuts = 0;
		var frameLog = Args.String( "-frame-log" ) is { } logPath ? new System.IO.StreamWriter( logPath ) : null;
		frameLog?.WriteLine( "frame,ms,cut,away,shadow_views,shadow_draws,shadow_texels,shadow_resident_mb" );
		var title = new BorealisGpuTitle();
		var titleName = $"Borealis Lab: {preset.Name}";
		Action<string> setTitle = text => window.Title = text;

		try
		{
			for ( var frame = 1; !window.CloseRequested; frame++ )
			{
				var start = System.Diagnostics.Stopwatch.GetTimestamp();
				Maps.MapRun.Pump( window );
				if ( window.CloseRequested ) break;
				var (w, h) = window.PixelSize;
				if ( w <= 0 || h <= 0 )
				{
					System.Threading.Thread.Sleep( 16 );
					frame--;
					continue;
				}
				if ( w != target.Color.Width || h != target.Color.Height )
				{
					gpu.WaitIdle();
					swapChain.Resize( w, h );
					target.Dispose();
					target = ViewTarget.Create( new Vector2Int( w, h ), 1, TextureFormat.RGBA16161616F, renderer.DepthFormat, "Borealis Lab" );
					view.Viewport = new Rect( 0, 0, w, h );
				}
				backend.BeginFrame();
				device.BeginFrame();
				if ( !swapChain.Acquire( out var image ) ) image = default;

				if ( preset.Orbit ) lab.MoveLights( RealTime.Now );
				var cut = RealTime.Now >= nextCut;
				if ( cut )
				{
					lookingAway = !lookingAway;
					cuts++;
					nextCut = RealTime.Now + cutSeconds;
					// -cut-mode orbit: to the far side of the scene and back, every light's size on screen changing; else away from
					// it, its lights out of view long enough to be evicted, and back
					var orbit = Args.String( "-cut-mode" ) == "orbit";
					lab.Aim( view, LabWorld.DefaultPitch, LabWorld.DefaultYaw + (lookingAway && orbit ? 180 : 0), lab.DefaultDistance * Args.Float( "-zoom", 1 ) );
					if ( lookingAway && !orbit ) view.Rotation = Rotation.From( -LabWorld.DefaultPitch, LabWorld.DefaultYaw + 180, 0 );
				}

				RenderHost.Current.NextFrame();
				renderer.Render( lab.World, view, target );

				var copy = gpu.BeginCommandList( QueueType.Graphics, "Borealis Lab to window" );
				if ( image.IsValid ) CrowdRun.CopyTo( gpu, copy, target, image );
				gpu.Submit( copy, swapChain: image.IsValid ? swapChain : null );
				if ( image.IsValid ) swapChain.Present();
				title.Frame( titleName, Sandbox.Rendering.ManagedFrameCounters.From( renderer.Stats ), null, device, view.Position, setTitle );
				backend.EndFrame();

				var ms = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
				if ( frame == 1 ) backend.Phase( "First frame" );
				else frameTimes[measured++ % frameTimes.Length] = ms;

				var stats = renderer.Stats;
				if ( frameLog is not null && csvLine.TryWrite( System.Globalization.CultureInfo.InvariantCulture, $"{frame},{ms:F3},{(cut ? 1 : 0)},{(lookingAway ? 1 : 0)},{stats.ShadowViews},{stats.ShadowDraws},{stats.ShadowTexels},{stats.ShadowResidentBytes / (1024.0 * 1024.0):F1}", out var written ) )
					frameLog.WriteLine( csvLine[..written] );

				if ( frames > 0 && frame >= frames ) break;
			}

			frameLog?.Dispose();
			frameLog = null;
			var summary = $"Borealis Lab: {string.Join( ", ", backend.Phases.Select( x => $"{x.Name} {x.Ms}ms" ) )}";
			if ( measured > 0 )
			{
				var count = Math.Min( measured, frameTimes.Length );
				Array.Sort( frameTimes, 0, count );
				summary += $"; {measured} more frames, median {frameTimes[count / 2]:F2}ms{(count < measured ? $" (last {count} frames)" : "")}";
			}
			if ( cuts > 0 ) summary += $"; {cuts} camera cuts";
			Log.Info( summary );
			Console.WriteLine( summary );
			Log.Info( $"Borealis Lab: {renderer.Stats}" );
			return gpu.ValidationErrors > 0 ? 1 : 0;
		}
		finally
		{
			frameLog?.Dispose();
			gpu.WaitIdle();
			target.Dispose();
			renderer.Dispose();
			RenderHost.Current = previousHost;
		}
	}

	static RenderView NewView( LabWorld lab, int width, int height )
	{
		var view = new RenderView { Name = "Borealis Lab", ClearColor = new Color( 0.08f, 0.09f, 0.11f ), Viewport = new Rect( 0, 0, width, height ) };
		lab.Aim( view, LabWorld.DefaultPitch, LabWorld.DefaultYaw, lab.DefaultDistance * Args.Float( "-zoom", 1 ) );
		return view;
	}
}
