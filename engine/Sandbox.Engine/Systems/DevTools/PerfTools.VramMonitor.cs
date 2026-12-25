using Borealis.Vulkan;

namespace Editor.Mcp;

internal static partial class PerfTools
{
	static VramRecording vramRecording;

	[McpTool( "perf_vram_monitor" )]
	[Description( "Sample the device-local heap and allocator categories every 250 ms on frames, including during loading. No resource walks. Start before joining a game; status or stop returns the latest sample, peak usage breakdown, loading peak, independent category peaks and a timeline of peak usage per interval. Short spikes between samples can be missed. One recording per process, retained until the next start." )]
	internal static object VramMonitor(
		[Description( "start, status (default), or stop. Works across connections." )] string action = "status",
		[Description( "On start, stop automatically after this many seconds (1 to 600, default 120)." )] int seconds = 120,
		[Description( "Maximum timeline rows, 1 to 100. Default 20." )] int limit = 20 )
	{
		switch ( action )
		{
			case "start":
				if ( vramRecording is { Recording: true } ) throw VramError( "VRAM monitor already running. Stop it first." );
				if ( seconds is < 1 or > 600 ) throw VramError( "seconds must be 1 to 600." );
				if ( Graphics.BorealisVulkanDevice is null ) return NoVram();
				vramRecording = new VramRecording( seconds );
				return new { Recording = true, Seconds = seconds, IntervalMs = 250 };
			case "status":
			case "stop":
				if ( vramRecording is null ) throw VramError( "Start perf_vram_monitor first with action: start." );
				if ( action == "stop" ) vramRecording.Stop();
				return vramRecording.Report( Math.Clamp( limit, 1, 100 ) );
			default:
				throw VramError( "action must be start, status or stop." );
		}
	}

	sealed class VramRecording
	{
		readonly List<VramSample> samples = new();
		readonly double end;
		public bool Recording { get; private set; } = true;

		public VramRecording( int seconds )
		{
			samples.Add( ReadVramSample( Graphics.BorealisVulkanDevice, streaming: false ) );
			end = samples[0].Time + seconds;
			EngineLoop.OnPerformanceUpdate += Tick;
		}

		void Tick()
		{
			var now = RealTime.NowDouble;
			if ( now >= end || Graphics.BorealisVulkanDevice is null ) Stop();
			else if ( now - samples[^1].Time >= 0.25 ) samples.Add( ReadVramSample( Graphics.BorealisVulkanDevice, streaming: false ) );
		}

		public void Stop()
		{
			if ( !Recording ) return;
			EngineLoop.OnPerformanceUpdate -= Tick;
			Recording = false;
			if ( Graphics.BorealisVulkanDevice is { } device ) samples.Add( ReadVramSample( device, streaming: false ) );
		}

		public object Report( int limit )
		{
			double At( VramSample s ) => Round( s.Time - samples[0].Time );
			var latest = samples[^1];
			var peak = samples.MaxBy( s => s.Heap.Usage );
			var loading = samples.Where( s => s.Loading ).MaxBy( s => s.Heap.Usage );
			var width = Math.Max( 0.25, (latest.Time - samples[0].Time) / limit );
			return new
			{
				Recording, Samples = samples.Count, Seconds = At( latest ),
				Latest = latest.Describe(),
				PeakAtSeconds = At( peak ), Peak = peak.Describe(),
				LoadingPeakAtSeconds = loading is null ? (double?)null : At( loading ),
				LoadingPeak = loading?.Describe(),
				MinimumHeadroomMiB = MiB( samples.Min( s => s.Heap.Budget - s.Heap.Usage ) ),
				PeakSystemFallbackMiB = MiB( samples.Max( s => s.Fallback ) ),
				CategoryPeaks = Enumerable.Range( 0, (int)MemoryCategory.Count ).Select( i =>
				{
					var sample = samples.MaxBy( s => s.Categories[i] );
					return new { Category = ((MemoryCategory)i).ToString(), Bytes = sample.Categories[i], MiB = MiB( sample.Categories[i] ), AtSeconds = At( sample ), sample.Loading };
				} ).Where( x => x.Bytes > 0 ).OrderByDescending( x => x.Bytes ).ToArray(),
				Timeline = samples.GroupBy( s => Math.Min( limit - 1, (int)((s.Time - samples[0].Time) / width) ) )
					.Select( g => g.MaxBy( s => s.Heap.Usage ) ).Select( s => new
					{
						AtSeconds = At( s ), s.Game, s.Map, s.Scene, s.Loading, UsageMiB = MiB( s.Heap.Usage ),
						BudgetMiB = MiB( s.Heap.Budget ), UsedMiB = MiB( s.Heap.Used ), ReservedMiB = MiB( s.Heap.Reserved ),
					} ).ToArray(),
			};
		}
	}
}
