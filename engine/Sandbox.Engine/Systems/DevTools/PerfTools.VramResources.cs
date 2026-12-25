using Borealis.Vulkan;
using System.IO;

namespace Editor.Mcp;

internal static partial class PerfTools
{
	[McpTool.ReadOnly( "perf_vram_resources" )]
	[Description( "Search live GPU allocations or a VRAM snapshot. Totals cover every match, not just this page. Flags are leads, not proof of waste: large images and lightmaps may be intentional; duplicate marks all allocations with the same file path, descriptor and size, not necessarily identical pixels. BC6H estimates compare tightly packed mip payloads of sampled, non-writable HDR cubes, not driver allocations. Check alpha, negative values and quality before compressing." )]
	internal static object VramResources(
		[Description( "Snapshot name. Omit for live resources; use a snapshot for stable paging." )] string capture = null,
		[Description( "all (default), texture, buffer or cube (including cube arrays)." )] string kind = "all",
		[Description( "Case-insensitive substring of the resource name or path." )] string name = null,
		[Description( "Case-insensitive texture format substring, e.g. RGBA16Float or BC6H." )] string format = null,
		[Description( "Minimum longest texture edge in texels. 0 includes buffers." )] int minDimension = 0,
		[Description( "Minimum allocation size in MiB." )] double minMiB = 0,
		[Description( "Memory category, e.g. MaterialTextures, Lightmaps or RenderTargets." )] string category = null,
		[Description( "Memory heap index, or -1 for external resources. Omit for all heaps." )] int? heap = null,
		[Description( "Filter by one flag: bc6h, oversized (4096+ texels on any edge), lightmap (category or name) or duplicate." )] string candidate = null,
		[Description( "bytes (default) or dimensions, largest first; format, type or path alphabetically, then largest first." )] string sort = "bytes",
		[Description( "Rows to return. Default 30, max 200." )] int limit = 30,
		[Description( "Rows to skip, for paging." )] int offset = 0 )
	{
		kind = kind?.ToLowerInvariant();
		candidate = candidate?.ToLowerInvariant();
		sort = sort?.ToLowerInvariant();
		if ( kind is not ("all" or "texture" or "buffer" or "cube") ) throw VramError( "kind must be all, texture, buffer or cube." );
		if ( candidate is not (null or "bc6h" or "oversized" or "lightmap" or "duplicate") ) throw VramError( "candidate must be bc6h, oversized, lightmap or duplicate." );
		if ( sort is not ("bytes" or "format" or "dimensions" or "type" or "path") ) throw VramError( "sort must be bytes, format, dimensions, type or path." );
		if ( !double.IsFinite( minMiB ) || minMiB < 0 || minDimension < 0 ) throw VramError( "minMiB and minDimension must be finite and non-negative." );
		if ( heap < -1 ) throw VramError( "heap must be a heap index or -1 for external resources." );
		MemoryCategory filter = default;
		if ( category is not null && (!Enum.TryParse( category, true, out filter ) || filter == MemoryCategory.Count || !category.Equals( Enum.GetName( filter ), StringComparison.OrdinalIgnoreCase )) )
			throw VramError( $"Unknown memory category '{category}'." );

		VramResource[] resources;
		if ( capture is not null ) resources = FindVramSnapshot( capture ).Resources;
		else if ( Sandbox.Graphics.BorealisVulkanDevice is { } device ) resources = ReadVramResources( device );
		else return NoVram();

		var duplicates = DuplicateAllocations( resources );
		var matches = new List<(int Index, int Edge, bool Oversized, bool Lightmap, bool Duplicate, long Bc6h, long Savings)>();
		long bytes = 0, deviceLocalBytes = 0, savings = 0;
		var minBytes = minMiB * 1024 * 1024;
		for ( int i = 0; i < resources.Length; i++ )
		{
			ref readonly var r = ref resources[i];
			if ( r.Bytes < minBytes || (heap.HasValue && r.Heap != heap) || (category is not null && r.Category != filter) ) continue;
			if ( name is not null && !r.Name.Contains( name, StringComparison.OrdinalIgnoreCase ) ) continue;

			var t = r.Texture;
			var cube = r.IsTexture && t.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray;
			if ( kind == "cube" ? !cube : kind != "all" && kind != r.Kind ) continue;
			if ( format is not null && (!r.IsTexture || !Enum.GetName( t.Format ).Contains( format, StringComparison.OrdinalIgnoreCase )) ) continue;
			var edge = r.IsTexture ? Math.Max( t.Width, Math.Max( t.Height, t.Depth ) ) : 0;
			if ( edge < minDimension ) continue;

			var oversized = edge >= 4096;
			var lightmap = r.IsTexture && (r.Category == MemoryCategory.Lightmaps || r.Name.Contains( "lightmap", StringComparison.OrdinalIgnoreCase ));
			var duplicate = duplicates.Contains( i );
			var (bc6h, saved) = cube ? Bc6hEstimate( t ) : default;
			if ( candidate == "bc6h" && saved == 0 || candidate == "oversized" && !oversized ||
				candidate == "lightmap" && !lightmap || candidate == "duplicate" && !duplicate ) continue;

			matches.Add( (i, edge, oversized, lightmap, duplicate, bc6h, saved) );
			bytes += r.Bytes;
			if ( r.DeviceLocal ) deviceLocalBytes += r.Bytes;
			savings += saved;
		}

		var ordered = sort switch
		{
			"dimensions" => matches.OrderByDescending( x => x.Edge ),
			"format" => matches.OrderBy( x => resources[x.Index].IsTexture ? Enum.GetName( resources[x.Index].Texture.Format ) : null, StringComparer.Ordinal ),
			"type" => matches.OrderBy( x => resources[x.Index].IsTexture ? Enum.GetName( resources[x.Index].Texture.Dimension ) : "buffer", StringComparer.OrdinalIgnoreCase ),
			"path" => matches.OrderBy( x => resources[x.Index].Name, StringComparer.OrdinalIgnoreCase ),
			_ => matches.OrderByDescending( x => resources[x.Index].Bytes ),
		};
		if ( sort != "bytes" ) ordered = ordered.ThenByDescending( x => resources[x.Index].Bytes );
		offset = Math.Clamp( offset, 0, matches.Count );
		var page = ordered.Skip( offset ).Take( Math.Clamp( limit, 1, 200 ) ).Select( x => new
		{
			Resource = resources[x.Index].Describe(),
			Flags = new { Bc6h = x.Savings > 0, x.Oversized, x.Lightmap, x.Duplicate },
			Bc6h = x.Savings > 0 ? new { PayloadBytes = x.Bc6h, SavingsBytes = x.Savings, SavingsMiB = MiB( x.Savings ) } : null,
		} ).ToArray();

		return new
		{
			Capture = capture,
			TotalResources = matches.Count,
			TotalBytes = bytes,
			TotalMiB = MiB( bytes ),
			DeviceLocalBytes = deviceLocalBytes,
			DeviceLocalMiB = MiB( deviceLocalBytes ),
			Bc6hSavingsBytes = savings,
			Bc6hSavingsMiB = MiB( savings ),
			NextOffset = NextOffset( offset, page.Length, matches.Count ),
			Resources = page,
		};
	}

	static (long Bytes, long Savings) Bc6hEstimate( in TextureInfo texture )
	{
		const TextureUsage writable = TextureUsage.Storage | TextureUsage.ColorTarget | TextureUsage.DepthTarget;
		if ( (texture.Usage & (TextureUsage.Sampled | writable)) != TextureUsage.Sampled || texture.Samples > 1 ) return default;
		if ( texture.Format is not (Format.RGBA16Float or Format.RGBA32Float or Format.RGB32Float or Format.RG11B10Float) ) return default;

		long source = 0, compressed = 0;
		for ( int mip = 0; mip < texture.Mips; mip++ )
		{
			var width = Math.Max( texture.Width >> mip, 1 );
			var height = Math.Max( texture.Height >> mip, 1 );
			source += (long)texture.Format.RowPitch( width ) * height;
			compressed += (long)Format.BC6HUfloat.RowPitch( width ) * Format.BC6HUfloat.Rows( height );
		}

		var faces = 6L * Math.Max( texture.Layers, 1 );
		return source > compressed ? (compressed * faces, (source - compressed) * faces) : default;
	}

	readonly record struct FileAllocation( string Path, long Bytes, bool IsTexture, TextureDimension Dimension, Format Format,
		int Width, int Height, int Depth, int Layers, int Mips, int Samples, TextureUsage TextureUsage, BufferUsage BufferUsage, MemoryLocation Location );

	static HashSet<int> DuplicateAllocations( VramResource[] resources )
	{
		var first = new Dictionary<FileAllocation, int>();
		var duplicates = new HashSet<int>();
		for ( int i = 0; i < resources.Length; i++ )
		{
			ref readonly var r = ref resources[i];
			if ( r.Heap < 0 || !Path.HasExtension( r.Name ) ) continue;
			var t = r.Texture;
			if ( r.IsTexture )
			{
				if ( !t.Content || (t.Usage & (TextureUsage.ColorTarget | TextureUsage.DepthTarget | TextureUsage.Storage)) != 0 ) continue;
			}
			else if ( !r.Name.Contains( '/' ) && !r.Name.Contains( '\\' ) ) continue;
			var key = new FileAllocation( r.Name.Replace( '\\', '/' ).ToLowerInvariant(), r.Bytes, r.IsTexture, t.Dimension, t.Format,
				t.Width, t.Height, t.Depth, t.Layers, t.Mips, t.Samples, t.Usage, r.Usage, r.Location );
			if ( first.TryAdd( key, i ) ) continue;
			duplicates.Add( first[key] );
			duplicates.Add( i );
		}
		return duplicates;
	}
}
