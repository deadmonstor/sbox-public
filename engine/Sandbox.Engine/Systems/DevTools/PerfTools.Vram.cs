using Borealis.Vulkan;
using Sandbox.Engine;
using System.Text.RegularExpressions;

namespace Editor.Mcp;

internal static partial class PerfTools
{
	static McpException VramError( string message ) => new( JsonRpcError.InvalidParams, message );
	static object NoVram() => new { Available = false, Reason = "No GPU allocator to read: a headless run, or a process without Borealis.Vulkan" };

	sealed class VramSample( Device device )
	{
		public readonly double Time = RealTime.NowDouble;
		public readonly string Game = Application.GameIdent;
		public readonly string Map = Application.Map?.Text;
		public readonly string Scene = Sandbox.Game.ActiveScene?.Name;
		public readonly bool Loading = IGameInstance.Current?.IsLoading ?? false;
		public readonly bool Integrated = device.Adapter.Integrated;
		public readonly bool HasMemoryBudget = device.HasMemoryBudget;
		public readonly long[] Categories = new long[(int)MemoryCategory.Count];
		public MemoryHeapBudget Heap;
		public long Fallback;
		public (long Resident, long Wanted, int Building)? Streaming;

		public object Describe() => new
		{
			Game, Map, Scene, Loading, Integrated, HasMemoryBudget,
			Heap = Heap.Index,
			CapacityMiB = MiB( Heap.Size ),
			UsageMiB = MiB( Heap.Usage ),
			BudgetMiB = MiB( Heap.Budget ),
			HeadroomMiB = MiB( Heap.Budget - Heap.Usage ),
			ReservedMiB = MiB( Heap.Reserved ),
			UsedBytes = Heap.Used,
			UsedMiB = MiB( Heap.Used ),
			CachedEmptyMiB = MiB( Heap.CachedEmpty ),
			LiveSlackMiB = MiB( Heap.LiveSlack ),
			HostVisibleMiB = MiB( Heap.HostVisible ),
			MappedMiB = MiB( Heap.Mapped ),
			SystemFallbackMiB = MiB( Fallback ),
			Categories = Categories.Select( (bytes, i) => new { Category = ((MemoryCategory)i).ToString(), Bytes = bytes, MiB = MiB( bytes ) } )
				.Where( x => x.Bytes != 0 ).OrderByDescending( x => x.Bytes ).ToArray(),
			Streaming = Streaming is { } s ? new { ResidentMiB = MiB( s.Resident ), WantedMiB = MiB( s.Wanted ), s.Building } : null,
		};
	}

	static VramSample ReadVramSample( Device device, bool streaming = true )
	{
		var sample = new VramSample( device );
		if ( streaming && RenderBackend.Default is BorealisVulkanRenderBackend backend )
		{
			// WantedBytes walks the streamer's list, which the frame thread can be compacting.
			if ( backend.FrameAhead ) BorealisVulkanRenderBackend.JoinRenderThread();
			sample.Streaming = backend.Services.StreamingStats;
		}
		sample.Heap = device.GetDeviceLocalUsage( sample.Categories, out sample.Fallback );
		return sample;
	}

	static VramResource[] ReadVramResources( Device device )
	{
		if ( RenderBackend.Default is BorealisVulkanRenderBackend { FrameAhead: true } ) BorealisVulkanRenderBackend.JoinRenderThread();
		return device.ListResourceMemory();
	}

	extension( in VramResource r )
	{
		string Kind => r.IsTexture ? "texture" : "buffer";
		string Id => $"{r.Kind}:{r.Index}:{r.Generation}";
		string ResourceKind => r.IsTexture ? "texture" : $"buffer {r.Location}";

		object Describe() => new
		{
			r.Id, r.Name, r.Kind, r.Bytes, SizeMiB = MiB( r.Bytes ), r.Heap, r.DeviceLocal, r.Fallback,
			Category = r.Category.ToString(),
			Usage = r.IsTexture ? r.Texture.Usage.ToString() : r.Usage.ToString(),
			Location = r.IsTexture ? null : r.Location.ToString(),
			Texture = r.IsTexture ? new
			{
				Dimension = r.Texture.Dimension.ToString(), Format = r.Texture.Format.ToString(),
				r.Texture.Width, r.Texture.Height, r.Texture.Depth, r.Texture.Layers, r.Texture.Mips, r.Texture.Samples, r.Texture.Content,
			} : null,
		};
	}

	[McpTool.ReadOnly( "perf_vram" )]
	[Description( "GPU memory now. DeviceLocal covers the largest local heap: process usage and budget (estimates without HasMemoryBudget), allocator used by category including pending frees, cached empty blocks and slack. System fallback spans heaps; streaming is a subset, not additional memory. Live resource groups and largest allocations include ALL heaps. Drill into perf_vram_resources by heap or category; use perf_vram_monitor for peaks instead of repeating this walk." )]
	internal static object Vram( [Description( "How many largest resources. Default 8, max 50." )] int limit = 8 )
	{
		if ( Graphics.BorealisVulkanDevice is not { } device ) return NoVram();
		limit = Math.Clamp( limit, 1, 50 );
		var all = ReadVramResources( device );
		var memory = device.DescribeMemory();
		var sample = ReadVramSample( device );
		int textures = 0;
		long textureBytes = 0, bufferBytes = 0;
		foreach ( ref readonly var resource in all.AsSpan() )
		{
			if ( resource.IsTexture )
			{
				textures++;
				textureBytes += resource.Bytes;
			}
			else bufferBytes += resource.Bytes;
		}

		static string Group( string name ) => name.Contains( '/' ) || name.Contains( '\\' )
			? string.Join( '/', name.Replace( '\\', '/' ).Split( '/', StringSplitOptions.RemoveEmptyEntries ).Take( 2 ) )
			: Regex.Replace( name, @"\d+", "#" );

		return new
		{
			Available = true,
			Renderer = "Borealis.Vulkan",
			DriverUsageMiB = MiB( sample.Heap.Usage ),
			DriverBudgetMiB = MiB( sample.Heap.Budget ),
			DeviceLocal = sample.Describe(),
			Memory = memory,
			Resources = device.DescribeResources(),
			TextureCount = textures,
			TexturesMiB = MiB( textureBytes ),
			BufferCount = all.Length - textures,
			BuffersMiB = MiB( bufferBytes ),
			ByKind = all.GroupBy( x => x.ResourceKind, x => x.Bytes ).Select( g => new { Kind = g.Key, Count = g.Count(), MiB = MiB( g.Sum() ) } ).OrderByDescending( g => g.MiB ).ToArray(),
			ByGroup = all.GroupBy( x => (Kind: x.ResourceKind, Group: Group( x.Name )), x => x.Bytes ).Select( g => new { g.Key.Kind, g.Key.Group, Count = g.Count(), MiB = MiB( g.Sum() ) } ).OrderByDescending( g => g.MiB ).Take( limit * 4 ).ToArray(),
			Largest = all.OrderByDescending( x => x.Bytes ).Take( limit ).Select( x => new
			{
				x.Name, Kind = x.ResourceKind, SizeMiB = MiB( x.Bytes ), x.Heap, x.DeviceLocal, x.Fallback, Category = x.Category.ToString(),
				Detail = x.IsTexture ? $"{x.Texture.Format} {x.Texture.Width}x{x.Texture.Height}x{Math.Max( x.Texture.Depth, x.Texture.Layers )}, {x.Texture.Mips} mips, {x.Texture.Dimension}, {x.Texture.Samples} samples" : x.Usage.ToString(),
			} ).ToArray(),
		};
	}
}
