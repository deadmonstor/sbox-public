using Borealis.Gpu.Vulkan;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Gpu;

/// <summary>The part manifest's lines read, parts queued from it, lines dropped and parts recorded (<see cref="Device.PartManifest"/>).</summary>
public readonly record struct PartManifestStats( int Loaded, int Queued, int Dropped, int Recorded );

/// <summary>Pipelines made on workers while their draws were skipped (<see cref="Device.DeferredPipelines"/>).</summary>
public readonly record struct DeferredPipelineStats( int Made, int Pending, int Failed, double AverageMs, double MaxMs, double AverageFrames, long SkippedDraws, long FramesWithSkips );

/// <summary>
/// Pipelines made on the builder threads while the draws that use them are skipped
/// (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>), and parts made ahead (<see cref="Device.QueuePipelineParts"/>).
/// </summary>
public sealed unsafe partial class Device
{
	// What a draw is waiting for goes first, then parts a run linked before (the part manifest), then guesses; all are made
	// by the builder threads. A part queued from the manifest carries its line, dropped if the part fails to make
	readonly Queue<(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, ulong Frame, long Requested)> buildQueue = new();
	readonly record struct PrepareWork( GraphicsPipelineInfo Info, PipelineParts Parts, string Line, BindingSlot[][] Slots = null, WholeWarm Whole = null, ulong Key = 0 );
	readonly PriorityQueue<PrepareWork, int> prepareQueue = new();
	readonly PriorityQueue<PrepareWork, int> speculativeQueue = new();
	readonly Queue<PrepareWork> demandedCompute = new();

	// A skipped pipeline's fragment part, made by another builder alongside the rest of it: goes before everything
	readonly Queue<(GraphicsPipelineInfo Info, PartKey Key)> urgentQueue = new();
	readonly HashSet<PartKey> urgentFragments = new();

	/// <summary>Whether a skipped pipeline's fragment part is made on a builder of its own (<c>BOREALIS_SPLIT_PARTS=0</c> turns it off, to compare).</summary>
	static readonly bool splitParts = Environment.GetEnvironmentVariable( "BOREALIS_SPLIT_PARTS" ) != "0";
	Thread[] builders;
	int building;

	// Of those building, deferred pipelines (not parts made ahead or for one): what DeferredPipelines counts as pending
	int buildingDeferred;
	bool stopBuilding;
	int deferredMade, deferredFailed;
	long deferredTicks, deferredMaxTicks, deferredFrames;
	long skippedDraws, framesWithSkips;
	readonly HashSet<ulong> skipFrames = new();

	/// <summary>
	/// Pipelines made on workers because a draw asked for one before its parts were made
	/// (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>): how many, still pending and failed, how long and how many frames
	/// they took on average and at most, draws skipped meanwhile and the frames that skipped any.
	/// </summary>
	public DeferredPipelineStats DeferredPipelines
	{
		get
		{
			int pending;
			lock ( buildQueue ) pending = buildQueue.Count + buildingDeferred;
			var made = Volatile.Read( ref deferredMade );
			var ms = Interlocked.Read( ref deferredTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			return new DeferredPipelineStats( made, pending, Volatile.Read( ref deferredFailed ), made > 0 ? ms / made : 0,
				Interlocked.Read( ref deferredMaxTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
				made > 0 ? Interlocked.Read( ref deferredFrames ) / (double)made : 0,
				Interlocked.Read( ref skippedDraws ), Interlocked.Read( ref framesWithSkips ) );
		}
	}

	/// <summary>
	/// Whether pipelines made with <see cref="GraphicsPipelineInfo.SkipUntilReady"/> are made on workers while their draws are
	/// skipped; off makes them where they're asked for, as every other pipeline is (tests that check a frame's pixels, say).
	/// On unless <c>-no-skip-draws</c> or <c>BOREALIS_SKIP_DRAWS=0</c>.
	/// </summary>
	public bool SkipDrawsUntilReady { get; set; } = !Environment.GetCommandLineArgs().Contains( "-no-skip-draws", StringComparer.OrdinalIgnoreCase )
		&& Environment.GetEnvironmentVariable( "BOREALIS_SKIP_DRAWS" ) != "0";

	/// <summary>Whether a pipeline can draw: false while workers make it (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>).</summary>
	public bool IsReady( PipelineHandle pipeline ) => Get( pipeline ).NativePipeline != 0;

	/// <summary>Why a deferred pipeline failed, or null if it is still being made or was made successfully.</summary>
	public Exception GetPipelineFailure( PipelineHandle pipeline ) => Volatile.Read( ref Get( pipeline ).Failure );

	static GraphicsPipelineInfo Snapshot( in GraphicsPipelineInfo info )
	{
		var owned = info;
		owned.Sets = Copy( info.Sets );
		owned.VertexConstants = Copy( info.VertexConstants );
		owned.FragmentConstants = Copy( info.FragmentConstants );
		owned.MeshConstants = Copy( info.MeshConstants );
		owned.TaskConstants = Copy( info.TaskConstants );
		owned.VertexBuffers = Copy( info.VertexBuffers );
		owned.Attributes = Copy( info.Attributes );
		owned.ColorFormats = Copy( info.ColorFormats );
		owned.Blend = Copy( info.Blend );
		return owned;
	}

	static T[] Copy<T>( T[] source ) => source is { Length: > 0 } ? (T[])source.Clone() : source;

	/// <summary>Add one command list's skips without touching device counters from the draw hot path.</summary>
	internal void CountSkippedDraws( int count, ulong frame )
	{
		Interlocked.Add( ref skippedDraws, count );
		lock ( skipFrames )
		{
			if ( skipFrames.Add( frame ) ) Interlocked.Increment( ref framesWithSkips );
		}
	}

	/// <summary>Whether the parts a pipeline links are all made, so linking it is quick.</summary>
	bool PartsReady( in GraphicsPipelineInfo info, ulong layout )
	{
		return PartReady( PipelineParts.PreRasterization, info, layout ) && PartReady( PipelineParts.FragmentShader, info, layout )
			&& (info.MeshShader.IsValid || PartReady( PipelineParts.VertexInput, info, layout )) && PartReady( PipelineParts.FragmentOutput, info, layout );
	}

	bool PartReady( PipelineParts kind, in GraphicsPipelineInfo info, ulong layout )
	{
		var key = new PartKeyWriter( (uint)kind, stackalloc byte[384] );
		var cache = WritePartKey( kind, info, layout, ref key, out _, out _ );
		lock ( partLock ) return cache.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue( key.Bytes, out var part ) && part.Ready && part.Failed is null;
	}

	/// <summary>A handle whose pipeline the builder threads make; draws with it are skipped until then.</summary>
	PipelineHandle Defer( in GraphicsPipelineInfo info, ulong layout )
	{
		var (index, generation) = Pipelines.Add( new PipelineRecord
		{
			Layout = layout,
			BindPoint = Vulkan.Vk.BindPointGraphics,
			RenderState = RenderStateBits.Pack( info ),
			Pending = true,
			Name = info.Name,
		} );

		var handle = new PipelineHandle( index, generation );
		var owned = Snapshot( info );
		lock ( buildQueue )
		{
			// Its fragment part, the slowest, on another builder while this one makes the others; the link waits for it. None
			// for one made whole (MakesWholeAtOnce)
			if ( splitParts && UsesLibraries( owned ) && owned.FragmentShader.IsValid && !MakesWholeAtOnce( owned, layout ) )
			{
				var key = new PartKeyWriter( (uint)PipelineParts.FragmentShader, stackalloc byte[384] );
				FragmentKey( owned, layout, ref key, out _ );
				lock ( partLock )
				{
					if ( !fragmentParts.GetAlternateLookup<ReadOnlySpan<byte>>().ContainsKey( key.Bytes ) )
					{
						var stored = new PartKey( key.Bytes );
						if ( urgentFragments.Add( stored ) ) urgentQueue.Enqueue( (owned, stored) );
					}
				}
			}
			buildQueue.Enqueue( (handle, owned, layout, FrameNumber, System.Diagnostics.Stopwatch.GetTimestamp()) );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}

		return handle;
	}

	/// <summary>
	/// Make a pipeline's parts on the builder threads, after any pipeline a draw is waiting for
	/// (<see cref="PreparePipelineParts"/> makes them on the calling thread). <paramref name="speculative"/> parts (a guess
	/// at what draws will ask for) go after the part manifest's, the lowest <paramref name="order"/> first. Does nothing
	/// without pipeline libraries.
	/// </summary>
	public void QueuePipelineParts( in GraphicsPipelineInfo info, PipelineParts parts = PipelineParts.All, bool speculative = false, int order = int.MaxValue )
	{
		if ( UsesLibraries( info ) ) Queue( Snapshot( info ), parts, null, speculative, order );
	}

	// The manifest's parts by rank: the order the last run first linked them
	void Queue( in GraphicsPipelineInfo info, PipelineParts parts, string line, bool speculative, int rank, BindingSlot[][] slots = null )
	{
		if ( !UsesLibraries( info ) ) return;
		lock ( buildQueue )
		{
			if ( stopBuilding ) return;
			var work = new PrepareWork( info, parts, line, slots );
			if ( speculative ) speculativeQueue.Enqueue( work, rank );
			else prepareQueue.Enqueue( work, rank );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}
	}

	//
	// The part manifest (PipelinePartManifest): parts linked in earlier runs, made on the builder threads as soon as they can be
	//

	PipelinePartManifest partManifest;

	// Binding layouts made for the manifest's parts, by what their slots are, kept until the device goes
	readonly Dictionary<string, BindingLayoutHandle> manifestLayouts = new();

	/// <summary>
	/// The part manifest (<c>pipeline-parts.txt</c> beside the pipeline cache): lines read from it, parts queued from it,
	/// lines dropped (their part failed) and parts recorded this run. Zero without pipeline libraries or a cache folder.
	/// </summary>
	public PartManifestStats PartManifest
	{
		get
		{
			var m = partManifest;
			return m is null ? default : new PartManifestStats( m.Loaded, m.Queued, m.Dropped, m.Recorded );
		}
	}

	/// <summary>Whether the device keeps a part manifest (<see cref="DeviceOptions.PipelinePartManifest"/>, with pipeline libraries and a cache folder).</summary>
	public bool PartManifestEnabled => partManifest is not null;

	/// <summary>
	/// Whether the part manifest has parts made from this shader's SPIR-V from an earlier run: they are queued as its module
	/// is made, so guessing its parts ahead is only extra work. Parts linked this run don't count: a first run guesses on.
	/// </summary>
	public bool PartsRecorded( ShaderHandle shader ) => partManifest is { } m && shader.IsValid && m.Has( ShaderHash( shader ) );

	/// <summary>Raised when discarding replay recipes leaves a shader without earlier parts.</summary>
	public event Action RecordedPartsExhausted;

	void DropRecorded( string line )
	{
		if ( partManifest?.Drop( line ) == true ) RecordedPartsExhausted?.Invoke();
	}

	void LoadPartManifest( DeviceOptions options )
	{
		if ( !pipelineLibraries || !options.PipelinePartManifest || options.PipelineCacheFolder is not { } folder ) return;
		partManifest = new PipelinePartManifest( System.IO.Path.Combine( folder, "pipeline-parts.txt" ) );
		spirvFolder = System.IO.Path.Combine( folder, "spirv" );
		queueingRecordedParts = options.QueueingRecordedParts;

		// Vertex input and output parts need no shader: made now, before any draw
		foreach ( var entry in partManifest.TakeUnshaded() ) QueueRecorded( entry, default, default );

		// Shader parts from the SPIR-V kept beside the manifest, in the order the last run first needed them, so a first
		// frame's parts don't wait for its program to compile or its variant to be made: the program's own module finds them
		// by SPIR-V. On a worker, so making the device doesn't wait for the files
		var shaders = partManifest.ShadersByRank();
		if ( shaders.Count > 0 ) spirvLoad = Task.Run( () => LoadRecordedSpirv( shaders ) );
	}

	// SPIR-V of shaders the manifest has parts of, by hash (spirv/<hash>.spv beside it), and the modules made from it
	string spirvFolder;
	Task spirvLoad;
	Action<UInt128> queueingRecordedParts;
	readonly HashSet<UInt128> spirvKept = new();
	readonly Dictionary<UInt128, ShaderHandle> replayModules = new();
	readonly Dictionary<UInt128, int> creatingModules = new();
	const int MaxReplayModules = 256;

	string SpirvPath( UInt128 hash ) => System.IO.Path.Combine( spirvFolder, $"{hash:x32}.spv" );

	void LoadRecordedSpirv( List<UInt128> shaders )
	{
		foreach ( var hash in shaders )
		{
			if ( disposed ) return;
			lock ( partLock )
			{
				// The program's own module came first.
				if ( modulesAlive.ContainsKey( hash ) ) continue;
			}

			byte[] spirv;
			try
			{
				spirv = System.IO.File.ReadAllBytes( SpirvPath( hash ) );
			}
			catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
			{
				continue;
			}

			try
			{
				// A damaged file isn't the SPIR-V it's named by: dropped
				if ( spirv.Length < 20 || spirv.Length % 4 != 0 || BitConverter.ToUInt32( spirv ) != 0x07230203 || SpirvHash( spirv ) != hash ) throw new ArgumentException( "damaged" );
				lock ( replayModules )
				{
					if ( replayModules.Count >= MaxReplayModules ) return;
					if ( creatingModules.ContainsKey( hash ) ) continue;
					lock ( partLock )
						if ( modulesAlive.ContainsKey( hash ) ) continue;

					var warm = CreateShaderModule( spirv, $"part manifest {(ulong)(hash >> 64):x16}", hash, recordSource: false );
					replayModules.Add( hash, warm );
				}
			}
			catch ( Exception e ) when ( e is ArgumentException or GpuException { IsDeviceLost: false } )
			{
				TryDelete( SpirvPath( hash ) );
			}
		}
	}

	/// <summary>Write the SPIR-V for a retained recipe, not for every new shader module.</summary>
	void WriteSpirv( ShaderHandle shader, UInt128 hash )
	{
		byte[] bytes;
		lock ( partLock )
		{
			if ( !shader.IsValid || !Shaders.IsAlive( shader.Index, shader.Generation ) ) return;
			ref var source = ref Shaders.Get( shader.Index, shader.Generation ).SpirvForManifest;
			bytes = source;
			source = null;
		}
		if ( bytes is null ) return;
		lock ( spirvKept )
		{
			if ( !spirvKept.Add( hash ) ) return;
		}

		var path = SpirvPath( hash );
		lock ( moduleDestroys )
		{
			moduleDestroys.RemoveAll( static task => task.IsCompletedSuccessfully );
			moduleDestroys.Add( Task.Run( () =>
			{
				var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
				try
				{
					System.IO.Directory.CreateDirectory( spirvFolder );
					System.IO.File.WriteAllBytes( temporary, bytes );
					System.IO.File.Move( temporary, path, overwrite: true );
				}
				catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
				{
					TryDelete( temporary );
					lock ( spirvKept ) spirvKept.Remove( hash );
				}
			} ) );
		}
	}

	/// <summary>At shutdown: SPIR-V files no manifest line names any more go.</summary>
	void PruneSpirv()
	{
		if ( partManifest is null || !System.IO.Directory.Exists( spirvFolder ) ) return;
		var named = partManifest.Shaders();
		try
		{
			foreach ( var file in System.IO.Directory.EnumerateFiles( spirvFolder, "*.spv" ) )
			{
				var name = System.IO.Path.GetFileNameWithoutExtension( file );
				if ( !UInt128.TryParse( name, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var hash ) || !named.Contains( hash ) ) TryDelete( file );
			}
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			// Tried again next time
		}
	}

	static void TryDelete( string path )
	{
		try
		{
			System.IO.File.Delete( path );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			// Left for the next prune
		}
	}

	/// <summary>The manifest's parts made from a shader with this SPIR-V, queued for the builder threads with this module.</summary>
	void QueueRecordedParts( ShaderHandle shader, UInt128 hash, ReadOnlySpan<byte> spirv )
	{
		if ( partManifest is null ) return;
		queueingRecordedParts?.Invoke( hash );
		if ( partManifest.Take( hash ) is not { } entries ) return;
		foreach ( var entry in entries ) QueueRecorded( entry, shader, spirv );
	}

	void QueueRecorded( PipelinePartManifest.Entry entry, ShaderHandle shader, ReadOnlySpan<byte> spirv )
	{
		if ( !PipelinePartManifest.Read( entry.Line, out var kind, out _, out var info, out var slots ) )
		{
			DropRecorded( entry.Line );
			return;
		}

		if ( kind == PipelinePartManifest.Compute && (shaderStatistics || !CanReplayCompute( spirv )) ) return;

		if ( kind is PipelineParts.PreRasterization or PipelinePartManifest.Compute ) info.VertexShader = shader;
		if ( kind == PipelineParts.FragmentShader ) info.FragmentShader = shader;

		info.Name = $"part manifest ({kind})";
		if ( kind == PipelinePartManifest.Compute )
		{
			EnqueueCompute( info, entry.Line, required: false, entry.Rank, slots );
		}
		else Queue( info, kind, entry.Line, speculative: false, entry.Rank, slots );
	}

	// Recipes are best-effort. Don't submit unvalidated specialised sizes or unsupported subgroup variants.
	bool CanReplayCompute( ReadOnlySpan<byte> spirv )
	{
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv );
		var literalSize = false;
		for ( int i = 5; i < words.Length; )
		{
			var count = (int)(words[i] >> 16);
			if ( count <= 0 || count > words.Length - i ) return false;
			var op = words[i] & 0xffff;
			if ( op == 54 ) break; // OpFunction: capabilities and execution modes precede the function bodies.
			if ( op == 17 && count >= 2 && words[i + 1] is >= 62 and <= 64 && !Capabilities.ComputeWaveOps ) return false;
			if ( op == 331 && count >= 3 && words[i + 2] == 38 ) return false; // LocalSizeId
			if ( op == 16 && count == 6 && words[i + 2] == 17 ) // LocalSize
			{
				var (x, y, z) = (words[i + 3], words[i + 4], words[i + 5]);
				if ( x > Limits.maxComputeWorkGroupSize[0] || y > Limits.maxComputeWorkGroupSize[1] || z > Limits.maxComputeWorkGroupSize[2]
					|| (ulong)x * y * z > Limits.maxComputeWorkGroupInvocations || x >= 512 && !Capabilities.MeshletDepthSort ) return false;
				literalSize = true;
			}
			i += count;
		}
		return literalSize;
	}

	//
	// Compute pipelines from the manifest: made whole on a builder, kept by their line until CreateComputePipeline asks
	//

	sealed class ComputeAhead
	{
		public ulong Pipeline;
		public bool Started;
		public bool Required;
		public bool Ready;
		public PrepareWork Work;
		public bool Demanded, Cancelled;
	}

	readonly Dictionary<string, ComputeAhead> computeAhead = new();

	// Lines CreateComputePipeline has had this run, made there or taken from a builder: a builder that hadn't started one
	// leaves it, and QueueComputePipeline doesn't queue it again
	readonly HashSet<string> computeMadeHere = new();

	int computeQueuedPending;
	long computeWaitTicks;

	/// <summary>Time waiting for a running warmup at first demand, separate from native pipeline creation.</summary>
	public double ComputeWarmupWaitMs => Volatile.Read( ref computeWaitTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

	/// <summary>
	/// Make a compute pipeline on the builder threads now, ahead of where it's asked for: <see cref="CreateComputePipeline"/>
	/// with the same shader (by its SPIR-V, or by its module without a part manifest), entry point, constants and set layouts
	/// takes it then, or waits for the builder making it. For pipelines a load knows its frames will ask for (a cull, a cube
	/// filter), so a frame's thread doesn't make them: hundreds of milliseconds each with an empty driver cache. Each is
	/// queued once a run, before parts made ahead; does nothing once the pipeline was made. False when it queued nothing:
	/// shader statistics are kept, or the pipeline was made, is being made or was queued before.
	/// </summary>
	public bool QueueComputePipeline( in ComputePipelineInfo info )
	{
		var owned = info;
		owned.Constants = Copy( info.Constants );
		owned.Sets = Copy( info.Sets );
		var line = ComputeLine( owned );
		if ( line is null ) return false;
		var recorded = new GraphicsPipelineInfo { VertexShader = owned.Shader, VertexEntry = owned.Entry, VertexConstants = owned.Constants, Sets = owned.Sets, Name = owned.Name };
		return EnqueueCompute( recorded, line, required: true, int.MinValue );
	}

	bool EnqueueCompute( in GraphicsPipelineInfo recorded, string line, bool required, int rank, BindingSlot[][] slots = null )
	{
		lock ( buildQueue )
		{
			if ( stopBuilding ) return false;
			var work = new PrepareWork( recorded, PipelinePartManifest.Compute, line, slots );
			lock ( computeAhead )
			{
				if ( computeMadeHere.Contains( line ) ) return false;
				if ( computeAhead.TryGetValue( line, out var existing ) )
				{
					if ( !required ) return false;
					if ( existing.Ready )
					{
						if ( existing.Pipeline != 0 || existing.Required ) return false;
						computeAhead[line] = new ComputeAhead { Required = true, Work = work };
					}
					else
					{
						if ( existing.Required ) return false;
						existing.Required = true;
						existing.Work = work;
					}
					computeQueuedPending++;
					// A running job is already using its recipe; an unstarted one is promoted on the prepare queue.
					if ( existing.Started && !existing.Ready ) return true;
				}
				else
				{
					computeAhead.Add( line, new ComputeAhead { Required = required, Work = work } );
					if ( required ) computeQueuedPending++;
				}
			}

			prepareQueue.Enqueue( work, rank );
			StartBuilders();
			Monitor.Pulse( buildQueue );
			return true;
		}
	}

	// A whole graphics pipeline made ahead (WarmGraphicsPipeline), on the prepare queue as parts are
	const PipelineParts WholeAhead = (PipelineParts)0x200;

	sealed class WholeWarm( in GraphicsPipelineInfo info, ulong layout )
	{
		// The queued build keeps managed shader owners alive. The completed equality recipe needs only identities.
		public readonly GraphicsPipelineInfo Info = info with
		{
			VertexShader = info.VertexShader.WithLifetime( null ),
			FragmentShader = info.FragmentShader.WithLifetime( null ),
			TaskShader = info.TaskShader.WithLifetime( null ),
			MeshShader = info.MeshShader.WithLifetime( null ),
		};
		public readonly ulong Layout = layout;
		public bool Started, Ready;
		public ulong Pipeline;
		public Exception Failure;
		public ulong QueuedFrame { get; init; }
	}

	const int MaxWholeWarm = 128;
	readonly Dictionary<ulong, WholeWarm> wholeWarm = new();
	int wholeWarmCount;

	/// <summary>
	/// Make a graphics pipeline ahead on the builder threads, after any pipeline a draw waits for, so creating it later is
	/// quick: its parts with pipeline libraries (<see cref="QueuePipelineParts"/>); without them (pipelines made whole, as on
	/// NVIDIA) retains the native pipeline until <see cref="CreateGraphicsPipeline"/> takes it. For pipelines a frame's
	/// thread otherwise makes itself when first drawn (a
	/// draw through a material object): the menu's UI, a load's morph atlas, 0.5-1.2 s each with an empty driver cache.
	/// Does nothing while shader statistics are kept.
	/// </summary>
	public void WarmGraphicsPipeline( in GraphicsPipelineInfo info )
	{
		if ( UsesLibraries( info ) )
		{
			QueuePipelineParts( info, PipelineParts.All, speculative: false, order: int.MinValue );
			return;
		}

		if ( shaderStatistics ) return;
		lock ( buildQueue )
		{
			if ( stopBuilding ) return;
			var retained = Snapshot( info );
			var layout = PipelineLayout( retained.Sets, graphics: true );
			var key = WholeKey( retained, layout, 0 );
			WholeWarm warm;
			lock ( wholeWarm )
			{
				if ( wholeWarm.ContainsKey( key ) || !MakeRoomForWholeWarm() ) return;
				wholeWarm.Add( key, warm = new WholeWarm( retained, layout ) { QueuedFrame = FrameNumber } );
				Volatile.Write( ref wholeWarmCount, wholeWarm.Count );
			}
			prepareQueue.Enqueue( new PrepareWork( retained, WholeAhead, null, Whole: warm, Key: key ), int.MinValue );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}
	}

	bool MakeRoomForWholeWarm()
	{
		if ( wholeWarm.Count < MaxWholeWarm ) return true;
		ulong oldestKey = 0;
		WholeWarm oldest = null;
		foreach ( var (key, warm) in wholeWarm )
		{
			if ( warm.Ready && (oldest is null || warm.QueuedFrame < oldest.QueuedFrame) ) (oldestKey, oldest) = (key, warm);
		}
		if ( oldest is null ) return false;
		wholeWarm.Remove( oldestKey );
		Vk.vkDestroyPipeline( Vk.Device, oldest.Pipeline, null );
		return true;
	}

	void MakeWholeAhead( in GraphicsPipelineInfo info, WholeWarm warm = null, ulong key = 0 )
	{
		var registered = warm is not null;
		var layout = registered ? warm.Layout : PipelineLayout( info.Sets, graphics: true );
		if ( !registered ) key = WholeKey( info, layout, 0 );
		var registration = warm;
		lock ( wholeWarm )
		{
			if ( !wholeWarm.TryGetValue( key, out warm ) )
			{
				if ( registered ) return; // The caller already took this job.
				if ( MakeRoomForWholeWarm() )
				{
					wholeWarm.Add( key, warm = new WholeWarm( info, layout ) { QueuedFrame = FrameNumber } );
					Volatile.Write( ref wholeWarmCount, wholeWarm.Count );
				}
			}
			else if ( registered && !ReferenceEquals( warm, registration ) ) return;
			else if ( warm.Layout != layout || !SameWholeRecipe( info, warm.Info ) )
			{
				// A hash collision can warm the driver, but can never deliver someone else's native pipeline.
				warm = null;
			}

			if ( warm is not null )
			{
				if ( warm.Started )
				{
					while ( !warm.Ready ) Monitor.Wait( wholeWarm );
					if ( warm.Failure is { } failure ) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( failure );
					return;
				}
				warm.Started = true;
			}
		}

		ulong pipeline = 0;
		Exception error = null;
		try
		{
			using ( Zone( ZonePipeline ) ) pipeline = MakeWholeNative( info, layout, 0, key );
			if ( warm is null ) Vk.vkDestroyPipeline( Vk.Device, pipeline, null );
		}
		catch ( Exception e )
		{
			error = e;
			throw;
		}
		finally
		{
			if ( warm is not null )
			{
				lock ( wholeWarm )
				{
					if ( error is not null )
					{
						wholeWarm.Remove( key );
						Volatile.Write( ref wholeWarmCount, wholeWarm.Count );
					}
					warm.Failure = error;
					warm.Pipeline = pipeline;
					warm.Ready = true;
					Monitor.PulseAll( wholeWarm );
				}
			}
		}
	}

	ulong TakeWholeAhead( in GraphicsPipelineInfo info, ulong layout, ulong key )
	{
		lock ( wholeWarm )
		{
			if ( !wholeWarm.TryGetValue( key, out var warm ) || warm.Layout != layout || !SameWholeRecipe( info, warm.Info ) ) return 0;
			while ( warm.Started && !warm.Ready ) Monitor.Wait( wholeWarm );
			if ( !wholeWarm.TryGetValue( key, out var current ) || current != warm ) return 0;
			wholeWarm.Remove( key );
			Volatile.Write( ref wholeWarmCount, wholeWarm.Count );
			return warm.Pipeline;
		}
	}

	void DestroyWholeWarm()
	{
		lock ( wholeWarm )
		{
			foreach ( var warm in wholeWarm.Values )
				if ( warm.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, warm.Pipeline, null );
			wholeWarm.Clear();
			Volatile.Write( ref wholeWarmCount, 0 );
		}
	}

	/// <summary>Compute pipelines <see cref="QueueComputePipeline"/> queued that no builder has finished making yet.</summary>
	public int ComputePipelinesQueued
	{
		get
		{
			lock ( computeAhead ) return computeQueuedPending;
		}
	}

	/// <summary>
	/// The line for a compute pipeline, which keys one made ahead (<see cref="QueueComputePipeline"/>) and the part manifest's
	/// record of it; null when a set's layout went. Without the manifest (no pipeline libraries, as on NVIDIA) modules aren't
	/// hashed, and the line keys it within this run only, by its module's handle: a pipeline a load queued was otherwise made
	/// where it was first dispatched, 0.1-0.8 s of a recording worker each with an empty driver cache.
	/// </summary>
	string ComputeLine( in ComputePipelineInfo info )
	{
		if ( shaderStatistics || !info.Shader.IsValid ) return null;
		try
		{
			var shader = partManifest is null ? new UInt128( info.Shader.Generation, info.Shader.Index ) : ShaderHash( info.Shader );
			return PipelinePartManifest.WriteCompute( info, shader, SlotsOf( info.Sets ) );
		}
		catch ( ArgumentException )
		{
			return null;
		}
	}

	/// <summary>The pipeline a builder made ahead for this line (waiting if it's being made), or 0 to make it here.</summary>
	ulong TakeComputeAhead( string line )
	{
		ComputeAhead ahead;
		lock ( buildQueue )
		{
			ObjectDisposedException.ThrowIf( stopBuilding, this );
			lock ( computeAhead )
			{
				if ( !computeAhead.TryGetValue( line, out ahead ) )
				{
					computeMadeHere.Add( line );
					return 0;
				}
				if ( !ahead.Ready && !ahead.Started && !ahead.Demanded )
				{
					ahead.Demanded = true;
					demandedCompute.Enqueue( ahead.Work );
					Monitor.PulseAll( buildQueue );
				}
			}
		}
		lock ( computeAhead )
		{
			var waitStart = ahead.Ready ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();

			while ( !ahead.Ready )
			{
				WaitingForComputeAheadForTests?.Invoke( line );
				Monitor.Wait( computeAhead );
			}
			ObjectDisposedException.ThrowIf( ahead.Cancelled, this );
			if ( waitStart != 0 ) Interlocked.Add( ref computeWaitTicks, System.Diagnostics.Stopwatch.GetTimestamp() - waitStart );

			if ( !computeAhead.TryGetValue( line, out var current ) || !ReferenceEquals( current, ahead ) ) return 0;
			computeAhead.Remove( line );
			computeMadeHere.Add( line );
			return ahead.Pipeline;
		}
	}

	/// <summary>Called with the line, under the lock, each time a caller is about to wait for a builder to finish its pipeline.</summary>
	internal Action<string> WaitingForComputeAheadForTests { get; set; }

	void MakeComputeAhead( string line )
	{
		ComputeAhead ahead;
		PrepareWork work;
		lock ( computeAhead )
		{
			if ( !computeAhead.TryGetValue( line, out ahead ) || ahead.Started || ahead.Ready ) return;
			ahead.Started = true;
			work = ahead.Work;
		}

		var recorded = work.Info;
		var info = new ComputePipelineInfo { Shader = recorded.VertexShader, Entry = recorded.VertexEntry, Constants = recorded.VertexConstants, Sets = recorded.Sets, Name = recorded.Name };
		ulong pipeline = 0;
		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			if ( work.Slots is not null ) info.Sets = ManifestSets( work.Slots );
			using ( Zone( ZonePipeline ) ) pipeline = MakeCompute( info, PipelineLayout( info.Sets, graphics: false ) );
			Interlocked.Add( ref computeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
			Interlocked.Increment( ref computeMade );
		}
		finally
		{
			// A failure leaves 0: the pipeline is made where asked, which reports it
			lock ( computeAhead )
			{
				ahead.Pipeline = pipeline;
				ahead.Ready = true;
				ahead.Work = default;
				if ( ahead.Required ) computeQueuedPending--;
				Monitor.PulseAll( computeAhead );
			}
		}
	}

	/// <summary>At shutdown: compute pipelines made ahead that nothing asked for.</summary>
	void DestroyComputeAhead()
	{
		lock ( computeAhead )
		{
			foreach ( var ahead in computeAhead.Values )
			{
				if ( ahead.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, ahead.Pipeline, null );
			}

			computeAhead.Clear();
		}
	}

	BindingLayoutHandle[] ManifestSets( BindingSlot[][] slots )
	{
		ValidateManifestSets( slots );
		var sets = new BindingLayoutHandle[slots.Length];
		lock ( manifestLayouts )
		{
			for ( int s = 0; s < slots.Length; s++ )
			{
				if ( slots[s].Length == 0 ) continue;

				var key = string.Join( ';', slots[s] );
				if ( !manifestLayouts.TryGetValue( key, out sets[s] ) ) manifestLayouts[key] = sets[s] = CreateBindingLayoutCore( slots[s], checkReplaySupport: true );
			}
		}

		return sets;
	}

	void ValidateManifestSets( BindingSlot[][] slots )
	{
		const int kinds = 6, stages = 8;
		Span<ulong> total = stackalloc ulong[kinds];
		Span<ulong> perStage = stackalloc ulong[stages * kinds];
		total.Clear();
		perStage.Clear();
		foreach ( var set in slots )
		{
			foreach ( var slot in set )
			{
				if ( !Capabilities.MeshShaders && (slot.Stages & (ShaderStages.Task | ShaderStages.Mesh)) != 0 )
					throw new ArgumentException( "The recorded layout uses mesh shader stages" );
				var kind = (int)slot.Type;
				var count = (uint)Math.Max( slot.Count, 1 );
				total[kind] += count;
				for ( int s = 0; s < stages; s++ )
					if ( ((uint)slot.Stages & (1u << s)) != 0 ) perStage[s * kinds + kind] += count;
			}
		}

		const int uniform = (int)BindingType.UniformBuffer, dynamic = (int)BindingType.UniformBufferDynamic;
		const int storage = (int)BindingType.StorageBuffer, sampled = (int)BindingType.SampledTexture;
		const int image = (int)BindingType.StorageTexture, sampler = (int)BindingType.Sampler;
		if ( total[uniform] > Limits.maxDescriptorSetUniformBuffers || total[dynamic] > Limits.maxDescriptorSetUniformBuffersDynamic
			|| total[storage] > Limits.maxDescriptorSetStorageBuffers || total[sampled] > Limits.maxDescriptorSetSampledImages
			|| total[image] > Limits.maxDescriptorSetStorageImages || total[sampler] > Limits.maxDescriptorSetSamplers )
			throw new ArgumentException( "The recorded layout exceeds pipeline descriptor limits" );
		for ( int s = 0; s < stages; s++ )
		{
			var count = perStage.Slice( s * kinds, kinds );
			var buffers = count[uniform] + count[dynamic];
			if ( buffers > Limits.maxPerStageDescriptorUniformBuffers || count[storage] > Limits.maxPerStageDescriptorStorageBuffers
				|| count[sampled] > Limits.maxPerStageDescriptorSampledImages || count[image] > Limits.maxPerStageDescriptorStorageImages
				|| count[sampler] > Limits.maxPerStageDescriptorSamplers
				|| buffers + count[storage] + count[sampled] + count[image] > Limits.maxPerStageResources )
				throw new ArgumentException( "The recorded layout exceeds per-stage descriptor limits" );
		}
	}

	/// <summary>
	/// Wait until the modules made from the part manifest's kept SPIR-V have queued their parts and nothing is queued or
	/// being made on the builder threads, or the timeout passes. For tests and measuring.
	/// </summary>
	public bool WaitForPendingPipelines( TimeSpan timeout )
	{
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;

		// The loader queues a module's parts after making it, on its own thread: a module made meanwhile with the same SPIR-V
		// finds it made and queues nothing, so until the loader is done the queues can be empty with parts still to come
		if ( spirvLoad is { } load )
		{
			try
			{
				if ( !load.Wait( (int)Math.Clamp( deadline - Environment.TickCount64, 0, int.MaxValue ) ) ) return false;
			}
			catch ( AggregateException )
			{
				// Reported where the loader's work is used
			}
		}

		lock ( buildQueue )
		{
			while ( urgentQueue.Count + demandedCompute.Count + buildQueue.Count + prepareQueue.Count + speculativeQueue.Count + building > 0 )
			{
				var left = deadline - Environment.TickCount64;
				if ( left <= 0 ) return false;
				Monitor.Wait( buildQueue, (int)Math.Min( left, int.MaxValue ) );
			}
		}

		return true;
	}

	bool holdBuilders;

	/// <summary>Whether the builder threads take nothing from their queues, for tests that queue work and then watch the order it's taken in.</summary>
	internal bool HoldBuilders
	{
		get => holdBuilders;
		set
		{
			lock ( buildQueue )
			{
				holdBuilders = value;
				Monitor.PulseAll( buildQueue );
			}
		}
	}

	/// <summary>Called as a builder takes work, under the queues' lock: true for a pipeline a draw skips, false for a part. For tests.</summary>
	internal Action<bool> BuilderTook { get; set; }

	// Builders making parts ahead (the manifest's, guesses), and how many are kept for what draws wait for
	int buildingAhead;
	const int ReservedBuilders = 2;

	// BOREALIS_BUILDER_PRIORITY=below or normal holds the builders at that priority whatever BuildersYield says, to compare
	static readonly ThreadPriority? builderPriority = Environment.GetEnvironmentVariable( "BOREALIS_BUILDER_PRIORITY" ) switch
	{
		"below" => ThreadPriority.BelowNormal,
		"normal" => ThreadPriority.Normal,
		_ => null,
	};

	bool buildersYield;

	/// <summary>
	/// Whether the pipeline builder threads run below normal priority, so the threads drawing and simulating frames take a
	/// processor from them first; the host sets it while frames are watched (no loading screen). The game's physics workers
	/// wait for each other at every solver stage, so one that loses its processor to a builder for a time slice holds up the
	/// whole step: with a backlog of pipelines after a load, normal-priority builders made frames of 100-170 ms. Behind a
	/// loading screen they stay at normal priority: below it, the load's own threads starve them while the draws about to be
	/// shown wait.
	/// </summary>
	public bool BuildersYield
	{
		get => Volatile.Read( ref buildersYield );
		set
		{
			// Set every frame: the lock only when it changes
			if ( Volatile.Read( ref buildersYield ) == value ) return;
			lock ( buildQueue )
			{
				if ( buildersYield == value ) return;
				buildersYield = value;
				if ( builders is null || stopBuilding ) return;
				foreach ( var builder in builders ) builder.Priority = BuilderPriority;
				Monitor.PulseAll( buildQueue );
			}
		}
	}

	ThreadPriority BuilderPriority => builderPriority ?? (buildersYield ? ThreadPriority.BelowNormal : ThreadPriority.Normal);

	/// <summary>
	/// Builders making things ahead at once, at most (under the queue's lock): all but the last two. While they yield
	/// (<see cref="BuildersYield"/>) where a thread's priority does nothing (outside Windows .NET leaves every thread at the
	/// same nice value), a quarter of the processors: with an empty driver cache the pipeline manifest's replay at startup,
	/// six builders on eight processors, made the menu show 3.5 s later.
	/// </summary>
	int AheadLimit => buildersYield && builderPriority is null && !OperatingSystem.IsWindows()
		? Math.Max( Math.Min( Environment.ProcessorCount / 4, builders.Length - ReservedBuilders ), 1 )
		: Math.Max( builders.Length - ReservedBuilders, 1 );

	/// <summary>The builder threads' priorities (none until the first is needed), for tests.</summary>
	internal ThreadPriority[] BuilderPriorities
	{
		get
		{
			lock ( buildQueue ) return builders is null ? [] : Array.ConvertAll( builders, b => b.Priority );
		}
	}

	/// <summary>Start the builder threads now rather than when they're first given work, for tests.</summary>
	internal void StartBuildersNow()
	{
		lock ( buildQueue ) StartBuilders();
	}

	// Under the build queue's lock
	void StartBuilders()
	{
		if ( builders is not null ) return;
		// All but two logical processors, at normal priority or below it while frames are watched (BuildersYield)
		builders = new Thread[int.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_BUILDERS" ), out var count ) && count > 0 ? count : Math.Clamp( Environment.ProcessorCount - 2, 2, 12 )];
		for ( int i = 0; i < builders.Length; i++ )
		{
			builders[i] = new Thread( Build ) { IsBackground = true, Priority = BuilderPriority, Name = $"Borealis.Gpu pipeline builder {i}" };
			builders[i].Start();
		}
	}

	bool FragmentNeedsBuilder( PartKey key )
	{
		lock ( partLock ) return !fragmentParts.ContainsKey( key );
	}

	void Build()
	{
		while ( true )
		{
			(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, ulong Frame, long Requested) job = default;
			PrepareWork prepare = default;
			PartKey urgentKey = null;
			bool isJob, ahead, guess = false;
			lock ( buildQueue )
			{
				// Parts made ahead never take the last builders: a draw's pipeline asked for meanwhile starts at once
				while ( (holdBuilders || urgentQueue.Count == 0 && demandedCompute.Count == 0 && buildQueue.Count == 0 && (prepareQueue.Count == 0 && speculativeQueue.Count == 0 || buildingAhead >= AheadLimit)) && !stopBuilding ) Monitor.Wait( buildQueue );
				if ( stopBuilding ) return;

				// Pipelines draws skip first, in the order asked for, each made by one builder; a fragment part split off for one
				// (Defer) only by a builder with no pipeline to start, so it shortens one being made. Taken first, a backlog's
				// split parts (each a compile of seconds with empty caches) all went before any pipeline: none of a hundred was
				// made in the 10 s after a cold Construct load
				var demanded = demandedCompute.TryDequeue( out prepare );
				isJob = !demanded && buildQueue.TryDequeue( out job );
				var extra = default( (GraphicsPipelineInfo Info, PartKey Key) );
				var urgent = !demanded && !isJob && urgentQueue.TryDequeue( out extra );
				if ( urgent )
				{
					urgentKey = extra.Key;
					prepare = new PrepareWork( extra.Info, PipelineParts.FragmentShader, null );
				}
				BuilderTook?.Invoke( isJob );
				ahead = !demanded && !urgent && !isJob;
				if ( ahead && !prepareQueue.TryDequeue( out prepare, out _ ) )
				{
					prepare = speculativeQueue.Dequeue();
					guess = true;
				}

				building++;
				if ( isJob ) buildingDeferred++;
				if ( ahead ) buildingAhead++;
			}

			try
			{
				if ( isJob ) MakeDeferred( job.Handle, job.Info, job.Layout, job.Frame, job.Requested );
				else if ( prepare.Parts == PipelinePartManifest.Compute ) MakeComputeAhead( prepare.Line );
				else if ( prepare.Parts == WholeAhead ) MakeWholeAhead( prepare.Info, prepare.Whole, prepare.Key );
				else if ( urgentKey is not null )
				{
					if ( FragmentNeedsBuilder( urgentKey ) )
						PrepareParts( prepare.Info, PipelineParts.FragmentShader, guess: false );
				}
				else
				{
					var info = prepare.Info;
					if ( prepare.Slots is not null ) info.Sets = ManifestSets( prepare.Slots );
					PrepareParts( info, prepare.Parts, guess );
				}
			}
			catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException )
			{
				if ( isJob )
				{
					lock ( partLock )
					{
						if ( !Pipelines.IsAlive( job.Handle.Index, job.Handle.Generation ) ) continue;
						ref var pipeline = ref Get( job.Handle );
						Volatile.Write( ref pipeline.Failure, e );
						Volatile.Write( ref pipeline.Pending, false );
					}

					Interlocked.Increment( ref deferredFailed );
					message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.PipelineFailed", $"{job.Info.Name}: {e.Message}" ) );
				}
				else if ( prepare.Line is { } line && e is not GpuException { IsDeviceLost: true } && ReplayShaderAlive( prepare.Info ) )
					DropRecorded( line );
			}
			finally
			{
				lock ( buildQueue )
				{
					building--;
					if ( urgentKey is not null ) urgentFragments.Remove( urgentKey );
					if ( isJob ) buildingDeferred--;
					if ( ahead ) buildingAhead--;
					Monitor.PulseAll( buildQueue );
				}
			}
		}
	}

	bool ReplayShaderAlive( in GraphicsPipelineInfo info )
	{
		var shader = info.VertexShader.IsValid ? info.VertexShader : info.FragmentShader;
		return !shader.IsValid || Shaders.IsAlive( shader.Index, shader.Generation );
	}

	void MakeDeferred( PipelineHandle handle, in GraphicsPipelineInfo info, ulong layout, ulong frame, long requested )
	{
		if ( !Pipelines.IsAlive( handle.Index, handle.Generation ) ) return;

		// Its owner destroyed a shader before the pipeline: it can never be made (said once, by name, in PipelineFailed)
		foreach ( var shader in (ReadOnlySpan<ShaderHandle>)[info.VertexShader, info.FragmentShader, info.MeshShader, info.TaskShader] )
		{
			if ( shader.IsValid && !Shaders.IsAlive( shader.Index, shader.Generation ) ) throw new InvalidOperationException( $"its shader module {shader.Index} was destroyed before the pipeline was made; destroy a pipeline before its shaders" );
		}

		ulong pipeline;
		SharedPipelineLink link = null;
		var optimised = false;
		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		using ( Zone( ZonePipeline ) )
		{
			if ( MakesWholeAtOnce( info, layout ) )
			{
				pipeline = MakeWholeAtOnce( info, layout );
				optimised = true;
			}
			else if ( UsesLibraries( info ) )
			{
				link = AcquireLink( AcquireParts( info, layout ), layout, LinksOptimisedAtOnce( info ) );
				pipeline = 0;
			}
			else
			{
				pipeline = MakeGraphics( info, layout, shaderStatistics ? CaptureStatistics : 0 );
			}
		}

		CountPipeline( started );
		if ( link is null ) SetName( VkObjectType.Pipeline, pipeline, info.Name );
		if ( shaderStatistics ) KeepStatistics( pipeline, info.Name );

		bool alive;
		lock ( partLock )
		{
			alive = Pipelines.IsAlive( handle.Index, handle.Generation );
			if ( alive )
			{
				ref var record = ref Pipelines.Get( handle.Index, handle.Generation );
				Volatile.Write( ref record.Link, link );
				record.Optimised = optimised;
				Volatile.Write( ref record.Pipeline, pipeline );
				Volatile.Write( ref record.Pending, false );
			}
			else
			{
				// Destroyed while it was made: nothing ever bound it
				if ( link is not null ) ReleaseLink( link );
				else Vk.vkDestroyPipeline( Vk.Device, pipeline, null );
			}
		}

		if ( !alive ) return;
		var took = System.Diagnostics.Stopwatch.GetTimestamp() - requested;
		Interlocked.Add( ref deferredTicks, took );
		Interlocked.Add( ref deferredFrames, (long)(FrameNumber - frame) );
		long max;
		while ( took > (max = Interlocked.Read( ref deferredMaxTicks )) && Interlocked.CompareExchange( ref deferredMaxTicks, took, max ) != max )
		{
		}

		Interlocked.Increment( ref deferredMade );
	}

	/// <summary>Stop the builder threads, finishing what they're making; what's still queued isn't made.</summary>
	void StopBuilding()
	{
		Thread[] threads;
		lock ( buildQueue )
		{
			stopBuilding = true;
			lock ( computeAhead )
			{
				foreach ( var pending in computeAhead.Values )
				{
					if ( pending.Started ) continue;
					pending.Cancelled = true;
					pending.Work = default;
					pending.Ready = true;
				}
				Monitor.PulseAll( computeAhead );
			}
			threads = builders;
			Monitor.PulseAll( buildQueue );
		}

		foreach ( var thread in threads ?? [] ) thread.Join();
		lock ( buildQueue )
		{
			urgentQueue.Clear();
			urgentFragments.Clear();
			buildQueue.Clear();
			prepareQueue.Clear();
			demandedCompute.Clear();
			speculativeQueue.Clear();
			lock ( computeAhead ) computeQueuedPending = 0;
			building = 0;
			buildingAhead = 0;
			Monitor.PulseAll( buildQueue );
		}
	}

	/// <summary>Warm this exact graphics pipeline on the calling worker, joining any library parts already being made.</summary>
	public void PrepareGraphicsWarmup( in GraphicsPipelineInfo info )
	{
		if ( shaderStatistics ) return;
		if ( UsesLibraries( info ) )
		{
			var layout = PipelineLayout( info.Sets, graphics: true );
			ReleaseParts( AcquireParts( info, layout ) );
		}
		else MakeWholeAhead( info );
	}
}
