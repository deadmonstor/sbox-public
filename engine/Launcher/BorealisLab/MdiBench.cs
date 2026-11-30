using Borealis.Gpu;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using GpuCullMode = Borealis.Gpu.CullMode;
using GpuDevice = Borealis.Gpu.Device;
using GpuVertexAttribute = Borealis.Gpu.VertexAttribute;
using TextureBarrier = Borealis.Gpu.TextureBarrier;
using V4 = System.Numerics.Vector4;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-mdi-bench</c>: what a draw costs the GPU's front end when meshes are drawn as many small indirect draws, as a
/// meshlet cull that writes a command per kept meshlet would draw them. One depth-only pass over 40,000 patches of
/// 98 sub-pixel triangles (64 vertices each, about 45% facing away, as Construct's prepass is), drawn as one draw, as
/// one multi-draw with a command per patch or per run of patches, and selected subsets as one draw or multi-draws
/// with tight and full-capacity count limits. Reports median GPU time and host recording cost over the frames.
/// <c>-width</c>/<c>-height</c> (1280x800), <c>-frames</c> (60), <c>-patches</c> (40000).
/// </summary>
internal static unsafe class MdiBench
{
	public static bool Requested => Args.Has( "-mdi-bench" );

	const int Side = 8, Quads = Side - 1, TrianglesPerPatch = Quads * Quads * 2, VerticesPerPatch = Side * Side;

	[StructLayout( LayoutKind.Sequential )]
	struct Command
	{
		public uint IndexCount, InstanceCount, FirstIndex;
		public int VertexOffset;
		public uint FirstInstance;
	}

	public static int Run()
	{
		var width = Args.Int( "-width", 1280 );
		var height = Args.Int( "-height", 800 );
		var frames = Args.Int( "-frames", 60 );
		var patches = Args.Int( "-patches", 40000 );
		var errors = 0;
		using var gpu = GpuDevice.Create( new DeviceOptions
		{
			ApplicationName = "Borealis Lab mdi",
			Validation = Args.Has( "-validation" ),
			Message = m =>
			{
				if ( m.Severity < MessageSeverity.Warning ) return;
				if ( m.Severity == MessageSeverity.Error ) Interlocked.Increment( ref errors );
				Console.WriteLine( $"[{m.Severity}] {m.Id}: {m.Text}" );
			},
		} );

		// Patches: an 8x8 vertex grid about 3 pixels across at a random place and depth, a random way round
		var random = new Random( 1 );
		var vertices = new V4[patches * VerticesPerPatch];
		var indices = new uint[patches * TrianglesPerPatch * 3];
		var pixel = new V4( 2f / width, 2f / height, 0, 0 );
		for ( int p = 0; p < patches; p++ )
		{
			var cx = (float)random.NextDouble() * 2 - 1;
			var cy = (float)random.NextDouble() * 2 - 1;
			var z = 0.01f + (float)random.NextDouble() * 0.9f;
			var flip = random.NextDouble() < 0.45;
			for ( int y = 0; y < Side; y++ )
				for ( int x = 0; x < Side; x++ )
					vertices[p * VerticesPerPatch + y * Side + x] = new V4( cx + x * 0.43f * pixel.X, cy + y * 0.43f * pixel.Y, z, 1 );

			// Pack even patches first so direct and indirect subset cases draw the same indices in the same order.
			var packed = p % 2 == 0 ? p / 2 : (patches + 1) / 2 + p / 2;
			var i = packed * TrianglesPerPatch * 3;
			for ( int y = 0; y < Quads; y++ )
			{
				for ( int x = 0; x < Quads; x++ )
				{
					uint a = (uint)(p * VerticesPerPatch + y * Side + x), b = a + 1, c = a + Side, d = c + 1;
					indices[i++] = a;
					indices[i++] = flip ? c : b;
					indices[i++] = flip ? b : c;
					indices[i++] = b;
					indices[i++] = flip ? c : d;
					indices[i++] = flip ? d : c;
				}
			}
		}

		var vertexBuffer = gpu.CreateBuffer( new BufferInfo { Size = vertices.Length * 16, Usage = BufferUsage.Vertex | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = "Mdi vertices" } );
		gpu.WriteBuffer<V4>( vertexBuffer, vertices );
		var indexBuffer = gpu.CreateBuffer( new BufferInfo { Size = indices.Length * 4, Usage = BufferUsage.Index | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = "Mdi indices" } );
		gpu.WriteBuffer<uint>( indexBuffer, indices );

		int[] runs = [1, 2, 4, 8, 32];
		var counts = runs.Select( k => (patches + k - 1) / k ).ToArray();
		var firstCommands = new int[runs.Length];
		var commands = new Command[counts.Sum()];
		for ( int r = 0, at = 0; r < runs.Length; r++ )
		{
			firstCommands[r] = at;
			var k = runs[r];
			for ( int first = 0; first < patches; first += k )
				commands[at++] = new Command { IndexCount = (uint)(Math.Min( k, patches - first ) * TrianglesPerPatch * 3), InstanceCount = 1, FirstIndex = (uint)(first * TrianglesPerPatch * 3) };
		}
		var commandBuffer = gpu.CreateBuffer( new BufferInfo { Size = commands.Length * sizeof( Command ), Usage = BufferUsage.Indirect | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = "Mdi commands" } );
		gpu.WriteBuffer<Command>( commandBuffer, commands );

		int[] selected = [.. new[] { patches / 2, patches / 8, patches / 32 }.Where( x => x > 0 ).Distinct()];
		var counted = gpu.Capabilities.DrawIndirectCount;
		BufferHandle countBuffer = default;
		if ( counted )
		{
			uint[] actualCounts = [.. counts.Select( x => (uint)x ), .. selected.Select( x => (uint)x )];
			countBuffer = gpu.CreateBuffer( new BufferInfo { Size = actualCounts.Length * 4, Usage = BufferUsage.Indirect | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = "Mdi counts" } );
			gpu.WriteBuffer<uint>( countBuffer, actualCounts );
		}

		var shader = gpu.CreateShader( MapsSpirv( "mdi.vs.spv" ), "mdi vs" );
		var pipeline = gpu.CreateGraphicsPipeline( new GraphicsPipelineInfo
		{
			VertexShader = shader,
			VertexEntry = "MainVs",
			Sets = [],
			VertexBuffers = [new VertexBufferLayout( 16 )],
			Attributes = [new GpuVertexAttribute( 0, 0, VertexFormat.Float4, 0 )],
			Topology = PrimitiveTopology.TriangleList,
			CullMode = GpuCullMode.Back,
			FrontFace = FrontFace.CounterClockwise,
			DepthTest = true,
			DepthWrite = true,
			DepthCompare = CompareFunction.GreaterEqual,
			Blend = [default],
			ColorFormats = [],
			DepthFormat = Format.D32Float,
			Samples = 1,
			Name = "mdi depth",
		} );

		var depth = gpu.CreateTexture( TextureInfo.RenderTarget( width, height, Format.D32Float, 1, "Mdi depth" ) );

		// Each case: name and how to draw it
		var cases = new List<(string Name, Action<CommandList> Draw)>
		{
			("one draw, all patches", l => l.DrawIndexed( indices.Length )),
		};

		for ( int r = 0; r < runs.Length; r++ )
		{
			var k = runs[r];
			var first = firstCommands[r];
			var count = counts[r];
			var countOffset = r * 4;
			cases.Add( ($"multi-draw, {count} commands of {k} patch{(k > 1 ? "es" : "")} ({k * TrianglesPerPatch} triangles)", l => l.DrawIndexedIndirect( commandBuffer, first * (long)sizeof( Command ), count, sizeof( Command ) )) );
			if ( counted ) AddCounted( first, countOffset, count, $"multi-draw with count, {count} commands of {k} patch{(k > 1 ? "es" : "")}" );
		}

		for ( int s = 0; s < selected.Length; s++ )
		{
			var count = selected[s];
			var countOffset = (runs.Length + s) * 4;
			cases.Add( ($"one draw, {count} selected patches", l => l.DrawIndexed( count * TrianglesPerPatch * 3 )) );
			cases.Add( ($"multi-draw, {count} selected patches", l => l.DrawIndexedIndirect( commandBuffer, 0, count, sizeof( Command ) )) );
			if ( !counted ) continue;
			AddCounted( 0, countOffset, count, $"multi-draw with count, {count} selected patches, max {count}" );
			AddCounted( 0, countOffset, patches, $"multi-draw with count, {count} selected patches, max {patches}" );
		}

		void AddCounted( int first, int countOffset, int maximum, string name )
			=> cases.Add( (name, l => l.DrawIndexedIndirectCount( commandBuffer, first * (long)sizeof( Command ), countBuffer, countOffset, maximum, sizeof( Command ) )) );

		var bits = gpu.TimestampValidBits( QueueType.Graphics );
		using var timestamps = bits > 0 ? gpu.CreateTimestamps( cases.Count * 2 ) : null;
		var period = gpu.Capabilities.TimestampPeriod / 1e6;
		var mask = FrameGpuTimings.Mask( bits );
		var times = cases.Select( _ => new List<double>() ).ToArray();
		var recordTimes = cases.Select( _ => new List<double>( frames ) ).ToArray();
		var ticks = new ulong[2];
		for ( int f = 0; f < frames + 5; f++ )
		{
			var list = gpu.BeginCommandList( QueueType.Graphics, "Mdi" );
			if ( timestamps is not null ) list.ResetTimestamps( timestamps, 0, cases.Count * 2 );
			list.SetPipeline( pipeline );
			for ( int c = 0; c < cases.Count; c++ )
			{
				list.Barrier( TextureBarrier.Transition( depth, ImageLayout.Undefined, ImageLayout.DepthTarget, PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetWrite, PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetRead | MemoryAccess.DepthTargetWrite ) );
				if ( timestamps is not null ) list.WriteTimestamp( timestamps, c * 2 );
				list.BeginRendering( [], DepthTarget.Of( depth, 0.0f ) );
				list.SetPipeline( pipeline );
				list.SetVertexBuffer( 0, vertexBuffer );
				list.SetIndexBuffer( indexBuffer, IndexFormat.UInt32 );
				var recordStart = Stopwatch.GetTimestamp();
				cases[c].Draw( list );
				if ( f >= 5 ) recordTimes[c].Add( Stopwatch.GetElapsedTime( recordStart ).TotalMilliseconds );
				list.EndRendering();
				if ( timestamps is not null ) list.WriteTimestamp( timestamps, c * 2 + 1 );
			}

			gpu.Submit( list );
			gpu.WaitIdle();
			if ( f < 5 || timestamps is null ) continue;
			for ( int c = 0; c < cases.Count; c++ )
				if ( timestamps.TryRead( c * 2, ticks ) ) times[c].Add( ((ticks[1] - ticks[0]) & mask) * period );
		}

		Console.WriteLine( $"{gpu.Adapter}: {patches} patches, {patches * TrianglesPerPatch / 1e6:0.00}M triangles, {width}x{height}, {frames} frames, validation errors {errors}" );
		if ( !counted ) Console.WriteLine( "Counted draws not supported; only direct and ordinary indirect cases were run." );
		if ( timestamps is null ) Console.WriteLine( "Graphics timestamps unavailable on this device." );
		for ( int c = 0; c < cases.Count; c++ )
		{
			var sorted = times[c];
			sorted.Sort();
			var gpuTime = sorted.Count == 0 ? "unavailable" :
				FormattableString.Invariant( $"{sorted[sorted.Count / 2],7:0.000} ms [{sorted[0]:0.000}-{sorted[^1]:0.000}]" );
			recordTimes[c].Sort();
			var recordMedian = recordTimes[c].Count > 0 ? recordTimes[c][recordTimes[c].Count / 2] : double.NaN;
			Console.WriteLine( FormattableString.Invariant( $"  GPU {gpuTime} ({sorted.Count}/{frames} samples), record {recordMedian:0.000} ms  {cases[c].Name}" ) );
		}

		gpu.WaitIdle();
		return errors > 0 ? 1 : 0;
	}

	static byte[] MapsSpirv( string name )
	{
		using var stream = typeof( MdiBench ).Assembly.GetManifestResourceStream( name ) ?? throw new InvalidOperationException( $"{name} isn't embedded" );
		var data = new byte[stream.Length];
		stream.ReadExactly( data );
		return data;
	}
}
