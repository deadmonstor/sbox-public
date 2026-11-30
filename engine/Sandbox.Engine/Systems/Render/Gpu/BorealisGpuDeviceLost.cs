using NativeEngine;
using System.Threading;
using GpuDevice = Borealis.Gpu.Device;
using GpuCrashReport = Borealis.Gpu.GpuCrashReport;

namespace Sandbox;

/// <summary>
/// What the process does when its Borealis.Gpu device is lost (<see cref="GpuDevice.IsLost"/>), as native does when its
/// own device is: log what the GPU was doing, tell the player, and exit. Nothing drawn after a loss reaches the screen, and
/// every frame would fail the same way. <c>-borealisgpu-keeprunning</c> keeps the process going instead (for tools that
/// read the state afterwards).
/// </summary>
internal static class BorealisGpuDeviceLost
{
	static int handled;

	/// <summary>Seconds to wait for the device's loss report (<see cref="GpuDevice.LostReport"/>) before logging without it.</summary>
	const double ReportWaitSeconds = 5;

	/// <summary>Whether a lost device was handled: said and, unless kept running, the process exiting.</summary>
	public static bool Handled => Volatile.Read( ref handled ) != 0;

	/// <summary>
	/// Saves what would otherwise be lost (the editor's unsaved scenes, as copies beside them) and says where each went.
	/// Set by the editor; nothing in the game.
	/// </summary>
	internal static Func<List<string>> SaveRecoveryCopies { get; set; }

	/// <summary>Handle the device's loss once, if it's lost. Called at the start of each frame and when a present fails.</summary>
	public static void Check( GpuDevice device )
	{
		if ( device is null || !device.IsLost || Interlocked.Exchange( ref handled, 1 ) != 0 ) return;

		// The thread that saw the loss writes the report after it marks the device lost: give it a moment
		var waited = System.Diagnostics.Stopwatch.StartNew();
		while ( device.LostReport is null && waited.Elapsed.TotalSeconds < ReportWaitSeconds ) Thread.Sleep( 10 );

		// Native's report (BuildGpuCrashReport): the verdict first, because everything below it is evidence for it, then the
		// whole report a line at a time so a long one isn't cut. The crash reporter gets it as one breadcrumb with native's
		// tags and fingerprint, and a report is sent and flushed before the exit below
		GpuCrashReport report = null;
		try
		{
			report = device.ReportLoss( BorealisGpuCrashReports.ShaderSource );
			if ( !device.LossReported && device.CrashReporter is not null )
				report = device.ReportLoss( BorealisGpuCrashReports.ShaderSource );
		}
		catch ( Exception e ) { Log.Error( e, "Couldn't build the GPU crash report" ); }

		if ( report is not null )
		{
			foreach ( var line in report.Conclusion.Split( '\n', StringSplitOptions.RemoveEmptyEntries ) ) Log.Error( line );
			foreach ( var line in report.Diagnostics.Split( '\n', StringSplitOptions.RemoveEmptyEntries ) ) Log.Error( line );
		}
		else Log.Error( $"Borealis.Gpu device lost. {device.LostReport}" );

		// Before the box: what's unsaved goes to copies (nothing in them needs the GPU)
		List<string> saved = null;
		try { saved = SaveRecoveryCopies?.Invoke(); }
		catch ( Exception e ) { Log.Error( e, "Couldn't save recovery copies" ); }

		if ( Utility.CommandLine.HasSwitch( "-borealisgpu-keeprunning" ) ) return;

		// The text native shows (CRenderThreadVulkan::GPUCrash); headless processes only log it
		EngineGlobal.Plat_MessageBox( "GPU Crash", "The graphics driver has crashed with an unspecified error.\n"
			+ "This is probably our fault but just to be sure, please try the following:\n"
			+ "- Make sure you have the latest graphics drivers installed.\n"
			+ "- Make sure Windows has all updates installed.\n"
			+ "- Disable any third party overlays, such as MSI Afterburner, Overwolf, Twitch Studio, etc.\n\n"
			+ "If the problem persists please make an issue with your Log.txt and vulkaninfo"
			+ (saved is { Count: > 0 } ? "\n\nUnsaved scenes were saved as copies beside them:\n" + string.Join( "\n", saved ) : "") );
		EngineGlobal.Plat_ExitProcess( 1 );
	}
}
