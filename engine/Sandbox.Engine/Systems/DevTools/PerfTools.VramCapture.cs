using Borealis.Vulkan;

namespace Editor.Mcp;

internal static partial class PerfTools
{
	const int MaxVramSnapshots = 8;
	static readonly List<VramSnapshot> VramSnapshots = new( MaxVramSnapshots );

	sealed record VramSnapshot( string Name, DateTime CapturedUtc, VramSample Sample, VramResource[] Resources, VramInventory Inventory )
	{
		public object Describe() => new { Name, CapturedUtc, Inventory, Sample = Sample.Describe() };
	}

	readonly record struct VramInventory( int Count, long Bytes, long DeviceLocalBytes )
	{
		public VramInventory Add( in VramResource resource ) =>
			new( Count + 1, Bytes + resource.Bytes, DeviceLocalBytes + (resource.DeviceLocal ? resource.Bytes : 0) );
	}

	static string VramSnapshotName( string name )
	{
		name = name?.Trim();
		if ( string.IsNullOrEmpty( name ) || name.Length > 64 ) throw VramError( "Snapshot name must be 1 to 64 characters." );
		return name;
	}

	static VramSnapshot FindVramSnapshot( string name )
	{
		name = VramSnapshotName( name );
		return VramSnapshots.Find( x => x.Name == name ) ?? throw VramError(
			$"No VRAM snapshot named '{name}'. Take one with perf_vram_capture. Available: {string.Join( ", ", VramSnapshots.Select( x => x.Name ) )}." );
	}

	[McpTool( "perf_vram_capture" )]
	[Description( "Save the current memory counters and all live textures and buffers for perf_vram_compare or perf_vram_resources. The last eight named snapshots stay in this process across game connections. Reusing a name replaces it and makes it the newest. Inventory bytes include system memory; use the sample for physical allocator totals." )]
	internal static object VramCapture( [Description( "Case-sensitive snapshot name, 1 to 64 characters, e.g. menu or in-game." )] string name )
	{
		name = VramSnapshotName( name );
		var device = Graphics.BorealisVulkanDevice;
		if ( device is null ) return NoVram();

		var sample = ReadVramSample( device );
		var resources = ReadVramResources( device );
		var inventory = new VramInventory();
		foreach ( ref readonly var resource in resources.AsSpan() )
			inventory = inventory.Add( resource );

		var snapshot = new VramSnapshot( name, DateTime.UtcNow, sample, resources, inventory );
		var replaced = VramSnapshots.RemoveAll( x => x.Name == name ) != 0;
		string evicted = null;
		if ( VramSnapshots.Count == MaxVramSnapshots )
		{
			evicted = VramSnapshots[0].Name;
			VramSnapshots.RemoveAt( 0 );
		}
		VramSnapshots.Add( snapshot );

		return new { Snapshot = snapshot.Describe(), Replaced = replaced, Evicted = evicted, OldestFirst = VramSnapshots.Select( x => x.Name ).ToArray() };
	}

	[McpTool.ReadOnly( "perf_vram_compare" )]
	[Description( "Compare two perf_vram_capture snapshots, candidate minus baseline. Added and removed match by kind, handle and generation. Growth and shrinkage group by kind and exact name, including replacements and duplicates. Inventory bytes cover all heaps, including system memory; DeviceLocalBytes are the device-local subset. Use heap and allocator deltas for physical memory, not resource sums. Totals include rows beyond the limit." )]
	internal static async Task<object> VramCompare(
		[Description( "Baseline snapshot name." )] string baseline,
		[Description( "Candidate snapshot name." )] string candidate,
		[Description( "How many rows per list, largest byte changes first. Default 10, max 100." )] int limit = 10 )
	{
		var a = FindVramSnapshot( baseline );
		var b = FindVramSnapshot( candidate );
		if ( ReferenceEquals( a, b ) ) throw VramError( "Pick two different VRAM snapshots." );

		return await Task.Run( () => CompareVramSnapshots( a, b, Math.Clamp( limit, 1, 100 ) ) );
	}

	readonly record struct VramNameDelta( string Kind, string Name, VramInventory Baseline, VramInventory Candidate )
	{
		public long DeltaBytes => Candidate.Bytes - Baseline.Bytes;
		public long DeltaDeviceLocalBytes => Candidate.DeviceLocalBytes - Baseline.DeviceLocalBytes;
	}

	static object CompareVramSnapshots( VramSnapshot a, VramSnapshot b, int limit )
	{
		var remaining = new Dictionary<(bool Texture, uint Index, uint Generation), int>( a.Resources.Length );
		var added = new List<int>();
		var names = new Dictionary<(string Kind, string Name), (VramInventory Baseline, VramInventory Candidate)>();
		for ( int i = 0; i < a.Resources.Length; i++ )
		{
			ref readonly var r = ref a.Resources[i];
			remaining.Add( (r.IsTexture, r.Index, r.Generation), i );
			var key = (r.Kind, r.Name);
			names[key] = (names.GetValueOrDefault( key ).Baseline.Add( r ), default);
		}
		for ( int i = 0; i < b.Resources.Length; i++ )
		{
			ref readonly var r = ref b.Resources[i];
			if ( !remaining.Remove( (r.IsTexture, r.Index, r.Generation) ) ) added.Add( i );
			var key = (r.Kind, r.Name);
			var totals = names.GetValueOrDefault( key );
			names[key] = (totals.Baseline, totals.Candidate.Add( r ));
		}

		object Changes( VramResource[] resources, IEnumerable<int> indices, int sign )
		{
			var total = new VramInventory();
			foreach ( var i in indices ) total = total.Add( resources[i] );
			return new
			{
				total.Count,
				DeltaBytes = sign * total.Bytes,
				DeltaDeviceLocalBytes = sign * total.DeviceLocalBytes,
				Resources = indices.OrderByDescending( i => resources[i].Bytes ).Take( limit )
					.Select( i => new { DeltaBytes = sign * resources[i].Bytes, Resource = resources[i].Describe() } ).ToArray()
			};
		}

		object ByName( int sign )
		{
			var changes = names.Where( x => sign * (x.Value.Candidate.Bytes - x.Value.Baseline.Bytes) > 0 );
			return new
			{
				Count = changes.Count(),
				DeltaBytes = changes.Sum( x => x.Value.Candidate.Bytes - x.Value.Baseline.Bytes ),
				Names = changes.OrderByDescending( x => sign * (x.Value.Candidate.Bytes - x.Value.Baseline.Bytes) ).Take( limit )
					.Select( x => new VramNameDelta( x.Key.Kind, x.Key.Name, x.Value.Baseline, x.Value.Candidate ) ).ToArray()
			};
		}

		var before = a.Sample.Heap;
		var after = b.Sample.Heap;
		return new
		{
			Baseline = a.Describe(),
			Candidate = b.Describe(),
			HeapDelta = new
			{
				UsageBytes = after.Usage - before.Usage,
				BudgetBytes = after.Budget - before.Budget,
				ReservedBytes = after.Reserved - before.Reserved,
				UsedBytes = after.Used - before.Used,
				StrandedBytes = after.Stranded - before.Stranded,
				CachedEmptyBytes = after.CachedEmpty - before.CachedEmpty,
				LiveSlackBytes = after.LiveSlack - before.LiveSlack
			},
			SystemFallbackDeltaBytes = b.Sample.Fallback - a.Sample.Fallback,
			AllocatorCategories = a.Sample.Categories.Select( ( bytes, i ) => new
			{
				Category = ((MemoryCategory)i).ToString(),
				BaselineBytes = bytes,
				CandidateBytes = b.Sample.Categories[i],
				DeltaBytes = b.Sample.Categories[i] - bytes
			} ).ToArray(),
			InventoryDelta = new
			{
				Count = b.Inventory.Count - a.Inventory.Count,
				Bytes = b.Inventory.Bytes - a.Inventory.Bytes,
				DeviceLocalBytes = b.Inventory.DeviceLocalBytes - a.Inventory.DeviceLocalBytes
			},
			UnchangedCount = b.Resources.Length - added.Count,
			Added = Changes( b.Resources, added, 1 ),
			Removed = Changes( a.Resources, remaining.Values, -1 ),
			Growth = ByName( 1 ),
			Shrinkage = ByName( -1 )
		};
	}
}
