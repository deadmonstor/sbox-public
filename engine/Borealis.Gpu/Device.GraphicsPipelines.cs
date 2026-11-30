using Borealis.Gpu.Vulkan;
using System.Buffers.Binary;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// The parts a graphics pipeline is linked from where the device has pipeline libraries
/// (<see cref="DeviceCapabilities.PipelineLibraries"/>), for <see cref="Device.PreparePipelineParts"/>.
/// </summary>
[Flags]
public enum PipelineParts
{
	/// <summary>No part.</summary>
	None = 0,

	/// <summary>Vertex buffers, attributes and topology. A mesh pipeline has none.</summary>
	VertexInput = 1,

	/// <summary>
	/// The vertex shader (a mesh pipeline's task and mesh shaders), its constants, the binding layouts, wireframe and depth
	/// clamp.
	/// </summary>
	PreRasterization = 2,

	/// <summary>The pixel shader, its constants and the binding layouts.</summary>
	FragmentShader = 4,

	/// <summary>Target formats, blending, samples and alpha to coverage.</summary>
	FragmentOutput = 8,

	/// <summary>Every part.</summary>
	All = 15,
}

/// <summary>
/// One part of graphics pipelines (VK_EXT_graphics_pipeline_library), made once for every pipeline whose info agrees on
/// what the part reads. Its fields change under <c>Device.partLock</c>.
/// </summary>
internal sealed class PipelinePart( PartKey key, uint kind, UInt128 shader, UInt128 task )
{
	public readonly PartKey Key = key;

	/// <summary>Which part (<c>VkGraphicsPipelineLibraryFlagBitsEXT</c>).</summary>
	public readonly uint Kind = kind;

	/// <summary>
	/// The SPIR-V hash of the shader a pre-rasterisation or fragment part was made from (zero for the others), the mesh
	/// shader's in a mesh pipeline, and of its task shader (zero for none): it goes when the last module with either does.
	/// </summary>
	public readonly UInt128 Shader = shader, Task = task;

	/// <summary>Kept in the part manifest this run (<see cref="PipelinePartManifest"/>).</summary>
	public bool Recorded;

	/// <summary>Made from a guess (<see cref="Device.QueuePipelineParts"/>, speculative), and whether a pipeline has linked it since.</summary>
	public bool Guessed, GuessUsed;

	/// <summary>The library, once made.</summary>
	public ulong Pipeline;

	public bool Ready;
	public Exception Failed;

	/// <summary>Pipelines linked from it that are alive, and links of it under way.</summary>
	public int Users;

	/// <summary>No longer in the cache (its shader was destroyed): destroyed when its last user goes.</summary>
	public bool Dropped;
}

/// <summary>
/// The parts a graphics pipeline was linked from: four, or three for a mesh pipeline (no vertex input). With the target
/// formats its output part was made for, which the link repeats.
/// </summary>
internal sealed class LinkedParts( PipelinePart vertexInput, PipelinePart preRasterization, PipelinePart fragment, PipelinePart output, string name, Format[] colorFormats, Format depthFormat )
{
	public readonly PipelinePart VertexInput = vertexInput, PreRasterization = preRasterization, Fragment = fragment, Output = output;
	public readonly string Name = name;
	public readonly Format[] ColorFormats = colorFormats;
	public readonly Format DepthFormat = depthFormat;
}

internal readonly record struct PipelineLinkKey( PipelinePart Input, PipelinePart PreRaster, PipelinePart Fragment, PipelinePart Output, ulong Layout, bool InitiallyOptimised );

internal sealed class SharedPipelineLink( PipelineLinkKey key, LinkedParts parts )
{
	public readonly PipelineLinkKey Key = key;
	public readonly LinkedParts Parts = parts;
	public int Users = 1;
	public ulong Pipeline;
	public bool Ready;
	public bool Optimised = key.InitiallyOptimised;
	public Exception Failure;
}

/// <summary>The bytes of the pipeline info a part reads, compared whole.</summary>
internal sealed class PartKey : IEquatable<PartKey>
{
	readonly byte[] bytes;
	readonly int hash;

	public PartKey( ReadOnlySpan<byte> bytes )
	{
		this.bytes = bytes.ToArray();
		hash = Hash( bytes );
	}

	public bool Equals( PartKey other ) => other is not null && hash == other.hash && bytes.AsSpan().SequenceEqual( other.bytes );
	public override bool Equals( object obj ) => Equals( obj as PartKey );
	public override int GetHashCode() => hash;

	static int Hash( ReadOnlySpan<byte> bytes )
	{
		var hasher = new HashCode();
		hasher.AddBytes( bytes );
		return hasher.ToHashCode();
	}

	internal sealed class Comparer : IEqualityComparer<PartKey>, IAlternateEqualityComparer<ReadOnlySpan<byte>, PartKey>
	{
		public static readonly Comparer Instance = new();
		public bool Equals( PartKey x, PartKey y ) => x.Equals( y );
		public int GetHashCode( PartKey key ) => key.hash;
		public bool Equals( ReadOnlySpan<byte> alternate, PartKey key ) => alternate.SequenceEqual( key.bytes );
		public int GetHashCode( ReadOnlySpan<byte> alternate ) => Hash( alternate );
		public PartKey Create( ReadOnlySpan<byte> alternate ) => new( alternate );
	}
}

/// <summary>Writes the fields a part reads into its key.</summary>
internal ref struct PartKeyWriter
{
	Span<byte> buffer;
	int length;

	public PartKeyWriter( uint kind, Span<byte> scratch )
	{
		buffer = scratch;
		Add( kind );
	}

	public void Add( uint value )
	{
		if ( length + 4 > buffer.Length )
		{
			var grown = new byte[buffer.Length * 2];
			buffer[..length].CopyTo( grown );
			buffer = grown;
		}
		BinaryPrimitives.WriteUInt32LittleEndian( buffer[length..], value );
		length += 4;
	}

	public void Add( int value ) => Add( (uint)value );
	public void Add( bool value ) => Add( value ? 1u : 0u );

	public void Add( ulong value )
	{
		Add( (uint)value );
		Add( (uint)(value >> 32) );
	}

	public void Add( UInt128 value )
	{
		Add( (ulong)value );
		Add( (ulong)(value >> 64) );
	}

	public void Add( string text )
	{
		Add( text?.Length ?? -1 );
		foreach ( var c in text ?? "" ) Add( (uint)c );
	}

	public void Add( SpecializationConstant[] constants )
	{
		Add( constants?.Length ?? 0 );
		foreach ( var c in constants ?? [] )
		{
			Add( c.Id );
			Add( c.Value );
		}
	}

	public readonly ReadOnlySpan<byte> Bytes => buffer[..length];

	/// <summary>A 128-bit hash of what was written.</summary>
	public readonly UInt128 Hash()
	{
		Span<byte> digest = stackalloc byte[32];
		System.Security.Cryptography.SHA256.HashData( buffer[..length], digest );
		return new UInt128( BinaryPrimitives.ReadUInt64LittleEndian( digest ), BinaryPrimitives.ReadUInt64LittleEndian( digest[8..] ) );
	}
}

/// <summary>
/// A graphics pipeline's render state that's dynamic in every pipeline Borealis.Gpu makes, packed so a command list
/// compares it with what it last set in one step: cull mode, front face, depth bias enable, depth test, write and compare,
/// stencil test, ops per face and masks.
/// </summary>
internal static class RenderStateBits
{
	public const int Cull = 0, FrontFace = 2, DepthBias = 3, DepthTest = 4, DepthWrite = 5, DepthCompare = 6, StencilTest = 9;
	public const int StencilFront = 10, StencilBack = 22, ReadMask = 34, WriteMask = 42;

	public const ulong CullMask = 3ul << Cull, FrontFaceMask = 1ul << FrontFace, DepthBiasMask = 1ul << DepthBias;
	public const ulong DepthTestMask = 1ul << DepthTest, DepthWriteMask = 1ul << DepthWrite, DepthCompareMask = 7ul << DepthCompare;
	public const ulong StencilTestMask = 1ul << StencilTest, StencilFrontMask = 0xFFFul << StencilFront, StencilBackMask = 0xFFFul << StencilBack;
	public const ulong ReadMaskMask = 0xFFul << ReadMask, WriteMaskMask = 0xFFul << WriteMask;

	public static ulong Pack( in GraphicsPipelineInfo info ) =>
		(ulong)info.CullMode << Cull
		| (ulong)info.FrontFace << FrontFace
		| (info.DepthBias ? DepthBiasMask : 0)
		| (info.DepthTest ? DepthTestMask : 0)
		| (info.DepthWrite ? DepthWriteMask : 0)
		| (ulong)info.DepthCompare << DepthCompare
		| (info.StencilTest ? StencilTestMask : 0)
		| Face( info.StencilFront ) << StencilFront
		| Face( info.StencilBack ) << StencilBack
		| (ulong)info.StencilReadMask << ReadMask
		| (ulong)info.StencilWriteMask << WriteMask;

	static ulong Face( StencilFace face ) => (ulong)face.Fail | (ulong)face.Pass << 3 | (ulong)face.DepthFail << 6 | (ulong)face.Compare << 9;

	public static int Field( ulong state, int shift, int bits ) => (int)(state >> shift) & ((1 << bits) - 1);
}

public sealed unsafe partial class Device
{
	// Pipeline libraries: on when the device has fast-linking graphics pipeline libraries and the options allow them
	bool pipelineLibraries;

	// Parts by what they read, one cache per kind, and the lock their fields and the swap of an optimised link change under
	readonly object partLock = new();
	readonly Dictionary<PartKey, PipelinePart> vertexInputParts = new( PartKey.Comparer.Instance ), preRasterizationParts = new( PartKey.Comparer.Instance ),
		fragmentParts = new( PartKey.Comparer.Instance ), outputParts = new( PartKey.Comparer.Instance );
	readonly Dictionary<UInt128, HashSet<PipelinePart>> partsByShader = new();
	readonly Dictionary<PipelineLinkKey, SharedPipelineLink> sharedLinks = new();

	// Optimised links waiting for the background threads, and how many are running
	readonly Queue<SharedPipelineLink> optimiseQueue = new();
	Thread[] optimisers;
	int optimising;
	bool stopOptimising;

	int partsMade, linksMade, optimisedMade, guessesMade, guessesUsed;
	long partTicks, linkTicks, optimiseTicks;
	int partsFailed, linksFailed, optimisesFailed, optimisesCancelled;
	readonly object partTiming = new();

	/// <summary>
	/// Parts made from guesses so far (<see cref="QueuePipelineParts"/> with speculative), and how many of them a pipeline
	/// has linked since: the rest were work for passes nothing drew (yet). Zero without pipeline libraries.
	/// </summary>
	public PartGuessStats PartGuesses => new( Volatile.Read( ref guessesMade ), Volatile.Read( ref guessesUsed ) );

	/// <summary>
	/// What pipeline libraries made so far (<see cref="DeviceCapabilities.PipelineLibraries"/>): parts and the
	/// milliseconds making them, fast links, optimised links made on the background threads, and links still waiting to be
	/// optimised. All zero without pipeline libraries.
	/// </summary>
	public PipelineLibraryStats PipelineLibraryCreation
	{
		get
		{
			int pending;
			lock ( optimiseQueue ) pending = optimiseQueue.Count + optimising;
			static double Ms( long ticks ) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			lock ( partTiming )
				return new PipelineLibraryStats( partsMade, Ms( partTicks ), linksMade, Ms( linkTicks ), optimisedMade, Ms( optimiseTicks ), pending )
				{
					PartsFailed = partsFailed,
					LinksFailed = linksFailed,
					OptimisesFailed = optimisesFailed,
					OptimisesCancelled = optimisesCancelled,
				};
		}
	}

	static readonly string partLog = Environment.GetEnvironmentVariable( "BOREALIS_PART_LOG" ) ?? (Array.IndexOf( Environment.GetCommandLineArgs(), "-pipeline-part-log" ) is var at and >= 0 && at + 1 < Environment.GetCommandLineArgs().Length ? Environment.GetCommandLineArgs()[at + 1] : null);
	static readonly object partLogLock = new();

	// Pipelines kept for their shader statistics are made whole: a link has none of its own. Mesh pipelines link three
	// parts: task and mesh shaders belong to pre-rasterisation, and there's no vertex input. So are pipelines whose name has
	// one of BOREALIS_WHOLE_PIPELINES' ';'-separated names in it, to find which pipeline a driver links wrong
	bool UsesLibraries( in GraphicsPipelineInfo info ) => pipelineLibraries && !shaderStatistics && !MadeWholeByName( info.Name );

	static readonly string[] wholePipelines = (Environment.GetEnvironmentVariable( "BOREALIS_WHOLE_PIPELINES" ) ?? "").Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );

	static bool MadeWholeByName( string name )
	{
		if ( wholePipelines.Length == 0 || name is null ) return false;
		foreach ( var whole in wholePipelines )
		{
			if ( name.Contains( whole, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// Create a graphics pipeline, through the device's pipeline cache. With pipeline libraries
	/// (<see cref="DeviceCapabilities.PipelineLibraries"/>) it's a fast link of four parts (three for a mesh pipeline, which
	/// has no vertex input), each made once for every pipeline
	/// that agrees on what it reads (<see cref="PreparePipelineParts"/> makes them ahead); an optimised link made on a
	/// background thread replaces it under the same handle once ready, and the fast one goes when the GPU is done with it.
	/// Every graphics pipeline takes its cull mode, front face, depth and stencil state as dynamic state, which the command
	/// list sets when it binds it.
	/// </summary>
	public PipelineHandle CreateGraphicsPipeline( in GraphicsPipelineInfo info )
	{
		CheckMultisampleLines( info );
		var layout = PipelineLayout( info.Sets, graphics: true );
		if ( info.MeshShader.IsValid && !Capabilities.MeshShaders ) throw new InvalidOperationException( $"{info.Name}: the device has no mesh shaders" );
		// One linked optimised at once is made on the builders too: that link takes as long as making the parts
		if ( info.SkipUntilReady && SkipDrawsUntilReady && !(UsesLibraries( info ) && PartsReady( info, layout ) && !LinksOptimisedAtOnce( info )) ) return Defer( info, layout );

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

		var (index, generation) = Pipelines.Add( new PipelineRecord
		{
			Pipeline = pipeline,
			Layout = layout,
			BindPoint = Vulkan.Vk.BindPointGraphics,
			RenderState = RenderStateBits.Pack( info ),
			Link = link,
			Optimised = optimised,
			Name = info.Name,
		} );

		return new PipelineHandle( index, generation );
	}

	int warnedMultisampleLines;

	void CheckMultisampleLines( in GraphicsPipelineInfo info )
	{
		// Direct3D 10.1+ only changes its line algorithm. Never change the attachment sample count to emulate it.
		if ( info.Samples <= 1 || info.MultisampleLines is not { } multisample
			|| !(info.Wireframe || info.Topology is PrimitiveTopology.LineList or PrimitiveTopology.LineStrip) ) return;
		var bit = multisample ? 1 : 2;
		if ( (Interlocked.Or( ref warnedMultisampleLines, bit ) & bit) == 0 )
			message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.LineRasterizationFallback",
				$"{info.Name}: Direct3D MultisampleEnable={multisample} line rasterization is not available; using the Vulkan device's line rasterizer" ) );
	}

	/// <summary>
	/// Make the parts of a graphics pipeline ahead of its first use (<see cref="PipelineParts"/>), on any thread, so creating
	/// it is only a fast link: a shader's pre-rasterisation and fragment parts as it loads, say. Parts already made or being
	/// made are skipped. Does nothing without pipeline libraries.
	/// </summary>
	public void PreparePipelineParts( in GraphicsPipelineInfo info, PipelineParts parts = PipelineParts.All ) => PrepareParts( info, parts, guess: false );

	// With guess, a guess's parts (counted in PartGuesses)
	void PrepareParts( in GraphicsPipelineInfo info, PipelineParts parts, bool guess )
	{
		if ( !UsesLibraries( info ) ) return;
		var layout = PipelineLayout( info.Sets, graphics: true );
		using ( Zone( ZonePipeline ) )
		{
			if ( (parts & PipelineParts.PreRasterization) != 0 ) Part( PipelineParts.PreRasterization, info, layout, use: false, guess );
			if ( (parts & PipelineParts.FragmentShader) != 0 ) Part( PipelineParts.FragmentShader, info, layout, use: false, guess );
			if ( (parts & PipelineParts.VertexInput) != 0 && !info.MeshShader.IsValid ) Part( PipelineParts.VertexInput, info, layout, use: false );
			if ( (parts & PipelineParts.FragmentOutput) != 0 ) Part( PipelineParts.FragmentOutput, info, layout, use: false );
		}
	}

	/// <summary>
	/// Wait until every optimised link queued so far has replaced its fast one, or the timeout passes; false if it passed.
	/// For measurements and tests.
	/// </summary>
	public bool WaitForOptimisedPipelines( TimeSpan timeout )
	{
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
		lock ( optimiseQueue )
		{
			while ( optimiseQueue.Count + optimising > 0 )
			{
				var left = deadline - Environment.TickCount64;
				if ( left <= 0 ) return false;
				Monitor.Wait( optimiseQueue, (int)Math.Min( left, int.MaxValue ) );
			}
		}

		return true;
	}

	/// <summary>Whether a pipeline's optimised link has replaced its fast one, for the tests.</summary>
	internal bool IsOptimised( PipelineHandle pipeline )
	{
		lock ( partLock )
		{
			ref var record = ref Get( pipeline );
			return record.Link?.Optimised ?? record.Optimised;
		}
	}

	/// <summary>Parts alive (in the caches or still used by pipelines), for the tests.</summary>
	internal int PartCount
	{
		get
		{
			lock ( partLock ) return vertexInputParts.Count + preRasterizationParts.Count + fragmentParts.Count + outputParts.Count;
		}
	}

	LinkedParts AcquireParts( in GraphicsPipelineInfo info, ulong layout )
	{
		PipelinePart vertexInput = null, preRasterization = null, fragment = null, output = null;
		try
		{
			preRasterization = Part( PipelineParts.PreRasterization, info, layout, use: true );
			fragment = Part( PipelineParts.FragmentShader, info, layout, use: true );
			if ( !info.MeshShader.IsValid ) vertexInput = Part( PipelineParts.VertexInput, info, layout, use: true );
			output = Part( PipelineParts.FragmentOutput, info, layout, use: true );
		}
		catch
		{
			lock ( partLock )
			{
				foreach ( var part in (ReadOnlySpan<PipelinePart>)[vertexInput, preRasterization, fragment, output] )
				{
					if ( part is not null ) Release( part );
				}
			}

			throw;
		}

		return new LinkedParts( vertexInput, preRasterization, fragment, output, info.Name, [.. info.ColorFormats ?? []], info.DepthFormat );
	}

	/// <summary>
	/// A part by its key: made here if nobody has it. With <paramref name="use"/>, waited for if another thread is making it
	/// and counted as used until <see cref="Release"/>; without, returned as it is.
	/// </summary>
	PipelinePart Part( PipelineParts kind, in GraphicsPipelineInfo info, ulong layout, bool use, bool guess = false )
	{
		PipelinePart part = null;
		try
		{
			var shaders = kind is PipelineParts.PreRasterization or PipelineParts.FragmentShader;
			bool make, record, guessUsed;
			UInt128 shader = 0, task = 0;
			long started = 0;

			// Keep the modules alive from key creation and publication until the maker is done with them.
			// A thread joining an existing part releases the read lock before waiting for the maker.
			if ( shaders ) shaderUse.EnterReadLock();
			try
			{
				var key = new PartKeyWriter( (uint)kind, stackalloc byte[384] );
				var cache = WritePartKey( kind, info, layout, ref key, out shader, out task );

				lock ( partLock )
				{
					// A destroy can already have dropped the shader's parts even if its worker hasn't removed the module.
					if ( kind == PipelineParts.PreRasterization )
					{
						CheckPartShader( info.MeshShader.IsValid ? info.MeshShader : info.VertexShader );
						if ( info.MeshShader.IsValid && info.TaskShader.IsValid ) CheckPartShader( info.TaskShader );
					}
					else if ( kind == PipelineParts.FragmentShader && info.FragmentShader.IsValid )
					{
						CheckPartShader( info.FragmentShader );
					}

					make = !cache.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue( key.Bytes, out part );
					if ( make )
					{
						var stored = new PartKey( key.Bytes );
						cache[stored] = part = new PipelinePart( stored, (uint)kind, shader, task ) { Guessed = guess };
						IndexPart( shader, part );
						if ( task != shader ) IndexPart( task, part );
					}
					if ( use ) part.Users++;

					// A guess's part linked: the guess was right (counted once)
					guessUsed = use && part.Guessed && !part.GuessUsed;
					if ( guessUsed ) part.GuessUsed = true;

					// Linked by a pipeline: kept for the next run, once a run (never per frame: a pipeline is made once)
					record = use && partManifest is not null && !part.Recorded;
					if ( record ) part.Recorded = true;
				}

				if ( make )
				{
					started = System.Diagnostics.Stopwatch.GetTimestamp();
					MakePart( cache, part, info, layout, started );
				}
			}
			finally
			{
				if ( shaders ) shaderUse.ExitReadLock();
			}

			if ( !make )
			{
				// Made ahead: another thread has it, so there's nothing to do here (and no reason to hold a worker).
				if ( !use ) return part;
				lock ( partLock )
				{
					while ( !part.Ready ) Monitor.Wait( partLock );
				}
			}

			if ( record ) Record( kind, info, shader );
			if ( guessUsed )
			{
				Interlocked.Increment( ref guessesUsed );
				if ( partLog is not null )
				{
					var line = $"{DateTime.Now:HH:mm:ss.fff} guessed {kind} {info.Name} shader {(ulong)(shader >> 64):x16} key {part.Key.GetHashCode():x8}\n";
					lock ( partLogLock ) System.IO.File.AppendAllText( partLog, line );
				}
			}

			if ( make && partLog is not null )
			{
				var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
				var constants = kind == PipelineParts.PreRasterization ? info.MeshShader.IsValid ? info.MeshConstants : info.VertexConstants : info.FragmentConstants;
				var line = $"{DateTime.Now:HH:mm:ss.fff} {(use ? "use" : guess ? "guess" : "ahead")} {kind} {ms:0} ms {info.Name} [{string.Join( ',', System.Linq.Enumerable.Select( constants ?? [], c => $"{c.Id}={c.Value}" ) )}] layout {layout:x} shader {(ulong)(shader >> 64):x16} samples {info.Samples} depth {info.DepthFormat} key {part.Key.GetHashCode():x8}\n";
				lock ( partLogLock ) System.IO.File.AppendAllText( partLog, line );
			}

			if ( part.Failed is GpuException { IsDeviceLost: false } gpuError ) throw new GpuException( $"{info.Name} ({kind}): {gpuError.Message}" );
			if ( part.Failed is { } error ) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( error );
			return part;
		}
		catch
		{
			if ( use && part is not null )
			{
				lock ( partLock ) Release( part );
			}

			throw;
		}
	}

	// Under partLock, which also orders publication against Destroy( ShaderHandle ) dropping the shader's parts.
	void CheckPartShader( ShaderHandle shader )
	{
		if ( shadersGoing.Contains( shader ) ) throw new ArgumentException( $"shader {shader.Index} was destroyed or never existed" );
	}

	void MakePart( Dictionary<PartKey, PipelinePart> cache, PipelinePart part, in GraphicsPipelineInfo info, ulong layout, long started )
	{
		var kind = (PipelineParts)part.Kind;
		ulong made = 0;
		Exception failed = null;
		try
		{
			made = MakeGraphicsWithShaders( info, kind, library: true, layout, 0 );
			SetName( VkObjectType.Pipeline, made, $"{info.Name} ({kind})" );
		}
		catch ( Exception e )
		{
			failed = e;
		}
		finally
		{
			lock ( partTiming )
			{
				if ( failed is not null ) partsFailed++;
				else
				{
					partTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
					partsMade++;
					if ( part.Guessed ) Interlocked.Increment( ref guessesMade );
				}
			}

			lock ( partLock )
			{
				part.Pipeline = made;
				part.Failed = failed;
				part.Ready = true;
				if ( failed is not null )
				{
					// A destroy may have dropped this entry already. Don't evict a new maker's entry.
					if ( cache.TryGetValue( part.Key, out var cached ) && cached == part )
					{
						cache.Remove( part.Key );
						UnindexPart( part.Shader, part );
						UnindexPart( part.Task, part );
					}
					part.Dropped = true;
				}

				Monitor.PulseAll( partLock );
				if ( part.Dropped && part.Users == 0 ) DestroyPart( part );
			}
		}
	}

	void Record( PipelineParts kind, in GraphicsPipelineInfo info, UInt128 shader )
	{
		// A mesh pipeline's pre-rasterisation part needs its task and mesh modules both: the manifest replays parts of one
		if ( kind == PipelineParts.PreRasterization && info.MeshShader.IsValid ) return;

		BindingSlot[][] sets;
		try
		{
			sets = SlotsOf( info.Sets );
		}
		catch ( ArgumentException )
		{
			// A binding layout went while a worker made the pipeline: not kept
			return;
		}

		if ( PipelinePartManifest.Write( kind, info, shader, sets ) is not { } line || !partManifest.Use( line, shader ) ) return;
		if ( shader != 0 ) WriteSpirv( kind == PipelineParts.PreRasterization ? info.VertexShader : info.FragmentShader, shader );
	}

	Dictionary<PartKey, PipelinePart> WritePartKey( PipelineParts kind, in GraphicsPipelineInfo info, ulong layout,
		ref PartKeyWriter key, out UInt128 shader, out UInt128 task )
	{
		shader = task = 0;
		switch ( kind )
		{
			case PipelineParts.VertexInput: VertexInputKey( info, ref key ); return vertexInputParts;
			case PipelineParts.PreRasterization: PreRasterizationKey( info, layout, ref key, out shader, out task ); return preRasterizationParts;
			case PipelineParts.FragmentShader: FragmentKey( info, layout, ref key, out shader ); return fragmentParts;
			case PipelineParts.FragmentOutput: OutputKey( info, ref key ); return outputParts;
			default: throw new ArgumentOutOfRangeException( nameof( kind ) );
		}
	}

	void VertexInputKey( in GraphicsPipelineInfo info, ref PartKeyWriter key )
	{
		key.Add( (int)info.Topology );
		key.Add( info.VertexBuffers?.Length ?? 0 );
		foreach ( var buffer in info.VertexBuffers ?? [] )
		{
			key.Add( buffer.Stride );
			key.Add( (int)buffer.StepRate );
		}

		key.Add( info.Attributes?.Length ?? 0 );
		foreach ( var attribute in info.Attributes ?? [] )
		{
			key.Add( attribute.Location );
			key.Add( attribute.Buffer );
			key.Add( (int)attribute.Format );
			key.Add( attribute.Offset );
		}
	}

	// A shader part is keyed by its SPIR-V and what its layout's sets hold, not by handles: a module or layout made again
	// with the same contents (another variant, the part manifest's replay) finds the part made
	void PreRasterizationKey( in GraphicsPipelineInfo info, ulong layout, ref PartKeyWriter key, out UInt128 shader, out UInt128 task )
	{
		var mesh = info.MeshShader.IsValid;
		key.Add( mesh );
		shader = ShaderHash( mesh ? info.MeshShader : info.VertexShader );
		task = mesh ? ShaderHash( info.TaskShader ) : 0;
		if ( mesh )
		{
			key.Add( task );
			key.Add( info.TaskShader.IsValid ? info.TaskEntry ?? "main" : null );
			key.Add( info.TaskShader.IsValid ? info.TaskConstants : null );
			key.Add( shader );
			key.Add( info.MeshEntry ?? "main" );
			key.Add( info.MeshConstants );
		}
		else
		{
			key.Add( shader );
			key.Add( info.VertexEntry ?? "main" );
			key.Add( info.VertexConstants );
		}

		key.Add( LayoutHash( layout ) );
		key.Add( info.Wireframe );
		key.Add( info.DepthClamp );
	}

	bool UsesFragmentWave32( in GraphicsPipelineInfo info ) => info.FragmentWave32 && Capabilities.FragmentWave32;

	void FragmentKey( in GraphicsPipelineInfo info, ulong layout, ref PartKeyWriter key, out UInt128 shader )
	{
		shader = ShaderHash( info.FragmentShader );
		key.Add( shader );
		key.Add( info.FragmentShader.IsValid ? info.FragmentEntry ?? "main" : null );
		key.Add( info.FragmentShader.IsValid ? info.FragmentConstants : null );
		key.Add( info.FragmentShader.IsValid && UsesFragmentWave32( info ) );
		key.Add( LayoutHash( layout ) );
	}

	void OutputKey( in GraphicsPipelineInfo info, ref PartKeyWriter key )
	{
		var colors = info.ColorFormats ?? [];
		key.Add( colors.Length );
		for ( int i = 0; i < colors.Length; i++ )
		{
			key.Add( (int)VkFormatOf( colors[i] ) );
			var blend = BlendOf( info, i );
			key.Add( blend.Enable );
			key.Add( (int)blend.SourceColor | (int)blend.DestinationColor << 8 | (int)blend.ColorOp << 16 );
			key.Add( (int)blend.SourceAlpha | (int)blend.DestinationAlpha << 8 | (int)blend.AlphaOp << 16 );
			key.Add( WriteMaskOf( blend ) );
		}

		key.Add( (int)VkFormatOf( info.DepthFormat ) );
		key.Add( Math.Max( info.Samples, 1 ) );
		key.Add( info.AlphaToCoverage );
		key.Add( info.SampleMask ?? uint.MaxValue );
	}

	/// <summary>A shader's SPIR-V hash; zero for none.</summary>
	UInt128 ShaderHash( ShaderHandle shader ) => shader.IsValid ? Shaders.Get( shader.Index, shader.Generation ).Hash : 0;

	static BlendState BlendOf( in GraphicsPipelineInfo info, int target ) => info.Blend is { Length: > 0 } ? info.Blend[Math.Min( target, info.Blend.Length - 1 )] : BlendState.Opaque;
	static uint WriteMaskOf( BlendState blend ) => blend.WriteMask == 0 ? Vulkan.Vk.ColorComponentAll : (uint)blend.WriteMask & Vulkan.Vk.ColorComponentAll;

	ulong LinkInitial( LinkedParts parts, ulong layout, bool optimise )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			var pipeline = Link( parts, layout, optimise );
			var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
			lock ( partTiming )
			{
				linkTicks += ticks;
				linksMade++;
				if ( optimise )
				{
					optimiseTicks += ticks;
					optimisedMade++;
				}
			}
			return pipeline;
		}
		catch
		{
			lock ( partTiming ) linksFailed++;
			throw;
		}
	}

	/// <summary>
	/// Link the parts into a pipeline (three for a mesh pipeline, four otherwise): fast, or optimised as a whole (slow, but
	/// as fast on the GPU as one made whole). The link gives the output part's target formats again.
	/// </summary>
	ulong Link( LinkedParts parts, ulong layout, bool optimise )
	{
		var libraries = stackalloc ulong[4];
		var count = 0;
		if ( parts.VertexInput is not null ) libraries[count++] = parts.VertexInput.Pipeline;
		libraries[count++] = parts.PreRasterization.Pipeline;
		libraries[count++] = parts.Fragment.Pipeline;
		libraries[count++] = parts.Output.Pipeline;
		var colorFormats = parts.ColorFormats.AsSpan();
		var formats = stackalloc VkFormat[colorFormats.Length];
		for ( int i = 0; i < colorFormats.Length; i++ ) formats[i] = VkFormatOf( colorFormats[i] );
		var depth = VkFormatOf( parts.DepthFormat );
		var rendering = new VkPipelineRenderingCreateInfo
		{
			sType = VkStructureType.PipelineRenderingCreateInfo,
			colorAttachmentCount = (uint)colorFormats.Length,
			pColorAttachmentFormats = formats,
			depthAttachmentFormat = depth,
			stencilAttachmentFormat = parts.DepthFormat.HasStencil() ? depth : VkFormat.Undefined,
		};
		var linked = new VkPipelineLibraryCreateInfoKHR
		{
			sType = VkStructureType.PipelineLibraryCreateInfoKhr,
			pNext = &rendering,
			libraryCount = (uint)count,
			pLibraries = libraries,
		};
		var create = new VkGraphicsPipelineCreateInfo
		{
			sType = VkStructureType.GraphicsPipelineCreateInfo,
			pNext = &linked,
			layout = layout,
			basePipelineIndex = -1,
			flags = optimise ? Vulkan.Vk.PipelineCreateLinkTimeOptimization : 0,
		};
		return CreateNativeGraphics( &create, parts.Name, linked: true );
	}

	/// <summary>
	/// Make a whole graphics pipeline from <paramref name="info"/>.
	/// </summary>
	ulong MakeGraphics( in GraphicsPipelineInfo info, ulong layout, uint flags )
	{
		var key = WholeKey( info, layout, flags );
		if ( flags == 0 && Volatile.Read( ref wholeWarmCount ) != 0 && TakeWholeAhead( info, layout, key ) is var warm and not 0 ) return warm;
		return MakeWholeNative( info, layout, flags, key );
	}

	ulong MakeWholeNative( in GraphicsPipelineInfo info, ulong layout, uint flags, ulong key )
	{
		EnterWhole( key );
		try
		{
			shaderUse.EnterReadLock();
			try
			{
				return MakeGraphicsWithShaders( info, PipelineParts.All, library: false, layout, flags );
			}
			finally
			{
				shaderUse.ExitReadLock();
			}
		}
		finally
		{
			ExitWhole( key );
		}
	}

	// Whole pipelines being made, by WholeKey
	readonly HashSet<ulong> wholeMaking = new();

	/// <summary>
	/// Wait until no other thread makes a whole pipeline with this <see cref="WholeKey"/>, then mark it as made here. Pipelines
	/// that differ only in dynamic state (culling, front face, depth test, write and compare, depth bias, stencil) are one
	/// pipeline to the driver: made after the first, the pipeline cache gives it at once, but made alongside it on another
	/// builder, it was compiled again (cold Construct: 15 of 174 pipelines, 7 s of the processors, 0.5-1 s each). A key that
	/// matches pipelines that differ otherwise only makes one wait for the other.
	/// </summary>
	void EnterWhole( ulong key )
	{
		lock ( wholeMaking )
		{
			while ( !wholeMaking.Add( key ) ) Monitor.Wait( wholeMaking );
		}
	}

	void ExitWhole( ulong key )
	{
		lock ( wholeMaking )
		{
			wholeMaking.Remove( key );
			Monitor.PulseAll( wholeMaking );
		}
	}

	/// <summary>A hash of what a whole pipeline is made from that isn't dynamic state (<see cref="MakeGraphicsWithShaders"/>).</summary>
	static ulong WholeKey( in GraphicsPipelineInfo info, ulong layout, uint flags )
	{
		var h = 14695981039346656037ul;
		void Add( ulong value ) => h = (h ^ value) * 1099511628211ul;
		void Shader( ShaderHandle shader, string entry, SpecializationConstant[] constants )
		{
			Add( ((ulong)shader.Generation << 32) | shader.Index );
			Add( (ulong)(entry?.GetHashCode() ?? 0) );
			if ( constants is null ) return;
			Add( (ulong)constants.Length );
			foreach ( var c in constants ) Add( ((ulong)c.Id << 32) | c.Value );
		}

		Shader( info.VertexShader, info.VertexEntry, info.VertexConstants );
		Shader( info.FragmentShader, info.FragmentEntry, info.FragmentConstants );
		Shader( info.MeshShader, info.MeshEntry, info.MeshConstants );
		Shader( info.TaskShader, info.TaskEntry, info.TaskConstants );
		Add( layout );
		Add( flags );
		Add( (ulong)info.Topology | (info.FragmentWave32 ? 1ul << 16 : 0) | (info.Wireframe ? 1ul << 17 : 0) | (info.DepthClamp ? 1ul << 18 : 0) | (info.AlphaToCoverage ? 1ul << 19 : 0) );
		Add( ((ulong)(uint)info.Samples << 32) | (uint)info.DepthFormat );
		Add( info.SampleMask ?? uint.MaxValue );
		foreach ( var buffer in info.VertexBuffers ?? [] ) Add( ((ulong)(uint)buffer.Stride << 32) | (uint)buffer.StepRate );
		foreach ( var attribute in info.Attributes ?? [] ) Add( (ulong)attribute.GetHashCode() );
		foreach ( var format in info.ColorFormats ?? [] ) Add( (uint)format );
		foreach ( var blend in info.Blend ?? [] ) Add( (ulong)blend.GetHashCode() );
		return h;
	}

	static bool SameWholeRecipe( in GraphicsPipelineInfo a, in GraphicsPipelineInfo b )
		=> a.VertexShader == b.VertexShader && a.FragmentShader == b.FragmentShader && a.MeshShader == b.MeshShader && a.TaskShader == b.TaskShader
			&& a.VertexEntry == b.VertexEntry && a.FragmentEntry == b.FragmentEntry && a.MeshEntry == b.MeshEntry && a.TaskEntry == b.TaskEntry
			&& a.VertexConstants.AsSpan().SequenceEqual( b.VertexConstants ) && a.FragmentConstants.AsSpan().SequenceEqual( b.FragmentConstants )
			&& a.MeshConstants.AsSpan().SequenceEqual( b.MeshConstants ) && a.TaskConstants.AsSpan().SequenceEqual( b.TaskConstants )
			&& a.Topology == b.Topology && a.FragmentWave32 == b.FragmentWave32 && a.Wireframe == b.Wireframe && a.DepthClamp == b.DepthClamp
			&& a.AlphaToCoverage == b.AlphaToCoverage && a.Samples == b.Samples && a.DepthFormat == b.DepthFormat
			&& (a.SampleMask ?? uint.MaxValue) == (b.SampleMask ?? uint.MaxValue)
			&& a.VertexBuffers.AsSpan().SequenceEqual( b.VertexBuffers ) && a.Attributes.AsSpan().SequenceEqual( b.Attributes )
			&& a.ColorFormats.AsSpan().SequenceEqual( b.ColorFormats ) && a.Blend.AsSpan().SequenceEqual( b.Blend );

	readonly ReaderWriterLockSlim shaderUse = new();

	ulong MakeGraphicsWithShaders( in GraphicsPipelineInfo info, PipelineParts parts, bool library, ulong layout, uint flags )
	{
		var vertexInputPart = (parts & PipelineParts.VertexInput) != 0;
		var preRasterizationPart = (parts & PipelineParts.PreRasterization) != 0;
		var fragmentPart = (parts & PipelineParts.FragmentShader) != 0;
		var outputPart = (parts & PipelineParts.FragmentOutput) != 0;
		using var strings = preRasterizationPart || (fragmentPart && info.FragmentShader.IsValid) ? new NativeStrings() : null;

		var stages = stackalloc VkPipelineShaderStageCreateInfo[3];
		var specializations = stackalloc VkSpecializationInfo[3];
		var stageCount = 0u;
		void Stage( uint stage, ShaderHandle shader, string entry, SpecializationConstant[] constants, VkPipelineShaderStageCreateInfo* stages, VkSpecializationInfo* specializations, NativeStrings strings )
		{
			stages[stageCount] = new VkPipelineShaderStageCreateInfo
			{
				sType = VkStructureType.PipelineShaderStageCreateInfo,
				stage = stage,
				module = Shaders.Get( shader.Index, shader.Generation ).Module,
				pName = strings.Add( entry ?? "main" ),
				pSpecializationInfo = Specialize( constants, &specializations[stageCount], strings ),
			};
			stageCount++;
		}

		// A mesh pipeline: task (if any) and mesh shaders, and no vertex input
		var meshPipeline = info.MeshShader.IsValid;
		if ( preRasterizationPart )
		{
			if ( meshPipeline && info.TaskShader.IsValid ) Stage( Vulkan.Vk.StageTask, info.TaskShader, info.TaskEntry, info.TaskConstants, stages, specializations, strings );
			if ( meshPipeline ) Stage( Vulkan.Vk.StageMesh, info.MeshShader, info.MeshEntry, info.MeshConstants, stages, specializations, strings );
			else Stage( Vulkan.Vk.StageVertex, info.VertexShader, info.VertexEntry, info.VertexConstants, stages, specializations, strings );
		}

		VkPipelineShaderStageRequiredSubgroupSizeCreateInfo fragmentSubgroup;
		if ( fragmentPart && info.FragmentShader.IsValid )
		{
			Stage( Vulkan.Vk.StageFragment, info.FragmentShader, info.FragmentEntry, info.FragmentConstants, stages, specializations, strings );
			if ( UsesFragmentWave32( info ) )
			{
				fragmentSubgroup = new VkPipelineShaderStageRequiredSubgroupSizeCreateInfo
				{
					sType = VkStructureType.PipelineShaderStageRequiredSubgroupSizeCreateInfo,
					requiredSubgroupSize = 32,
				};
				stages[stageCount - 1].pNext = &fragmentSubgroup;
			}
		}

		var buffers = info.VertexBuffers ?? [];
		var attributes = info.Attributes ?? [];
		var vkBuffers = stackalloc VkVertexInputBindingDescription[Math.Max( buffers.Length, 1 )];
		var vkAttributes = stackalloc VkVertexInputAttributeDescription[Math.Max( attributes.Length, 1 )];
		for ( int i = 0; i < buffers.Length; i++ ) vkBuffers[i] = new VkVertexInputBindingDescription { binding = (uint)i, stride = (uint)buffers[i].Stride, inputRate = (int)buffers[i].StepRate };
		for ( int i = 0; i < attributes.Length; i++ )
		{
			vkAttributes[i] = new VkVertexInputAttributeDescription { location = (uint)attributes[i].Location, binding = (uint)attributes[i].Buffer, format = attributes[i].Format.ToVk(), offset = (uint)attributes[i].Offset };
		}

		var vertexInput = new VkPipelineVertexInputStateCreateInfo
		{
			sType = VkStructureType.PipelineVertexInputStateCreateInfo,
			vertexBindingDescriptionCount = (uint)buffers.Length,
			pVertexBindingDescriptions = vkBuffers,
			vertexAttributeDescriptionCount = (uint)attributes.Length,
			pVertexAttributeDescriptions = vkAttributes,
		};

		var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { sType = VkStructureType.PipelineInputAssemblyStateCreateInfo, topology = (int)info.Topology };
		var viewport = new VkPipelineViewportStateCreateInfo { sType = VkStructureType.PipelineViewportStateCreateInfo, viewportCount = 1, scissorCount = 1 };

		// Cull mode, front face and depth bias enable are dynamic: these are what a pipeline made whole starts with
		var raster = new VkPipelineRasterizationStateCreateInfo
		{
			sType = VkStructureType.PipelineRasterizationStateCreateInfo,
			depthClampEnable = info.DepthClamp ? 1u : 0u,
			polygonMode = info.Wireframe ? 1 : 0,
			cullMode = (uint)info.CullMode,
			frontFace = (int)info.FrontFace,
			depthBiasEnable = info.DepthBias ? 1u : 0u,
			lineWidth = 1,
		};

		uint* sampleMask = stackalloc uint[2] { info.SampleMask ?? uint.MaxValue, uint.MaxValue };
		var multisample = new VkPipelineMultisampleStateCreateInfo
		{
			sType = VkStructureType.PipelineMultisampleStateCreateInfo,
			rasterizationSamples = (uint)Math.Max( info.Samples, 1 ),
			pSampleMask = info.SampleMask.HasValue ? sampleMask : null,
			alphaToCoverageEnable = info.AlphaToCoverage ? 1u : 0u,
		};

		static VkStencilOpState Stencil( StencilFace face, byte read, byte write ) => new()
		{
			failOp = (int)face.Fail,
			passOp = (int)face.Pass,
			depthFailOp = (int)face.DepthFail,
			compareOp = (int)face.Compare,
			compareMask = read,
			writeMask = write,
		};

		// Dynamic too, but for depth bounds (never tested)
		var depthStencil = new VkPipelineDepthStencilStateCreateInfo
		{
			sType = VkStructureType.PipelineDepthStencilStateCreateInfo,
			depthTestEnable = info.DepthTest ? 1u : 0u,
			depthWriteEnable = info.DepthWrite ? 1u : 0u,
			depthCompareOp = (int)info.DepthCompare,
			stencilTestEnable = info.StencilTest ? 1u : 0u,
			front = Stencil( info.StencilFront, info.StencilReadMask, info.StencilWriteMask ),
			back = Stencil( info.StencilBack, info.StencilReadMask, info.StencilWriteMask ),
		};

		var colorFormats = info.ColorFormats ?? [];
		var vkColorFormats = stackalloc VkFormat[Math.Max( colorFormats.Length, 1 )];
		var blends = stackalloc VkPipelineColorBlendAttachmentState[outputPart ? Math.Max( colorFormats.Length, 1 ) : 0];
		for ( int i = 0; outputPart && i < colorFormats.Length; i++ )
		{
			vkColorFormats[i] = VkFormatOf( colorFormats[i] );
			var blend = BlendOf( info, i );
			blends[i] = new VkPipelineColorBlendAttachmentState
			{
				blendEnable = blend.Enable ? 1u : 0u,
				srcColorBlendFactor = (int)blend.SourceColor,
				dstColorBlendFactor = (int)blend.DestinationColor,
				colorBlendOp = (int)blend.ColorOp,
				srcAlphaBlendFactor = (int)blend.SourceAlpha,
				dstAlphaBlendFactor = (int)blend.DestinationAlpha,
				alphaBlendOp = (int)blend.AlphaOp,
				colorWriteMask = WriteMaskOf( blend ),
			};
		}

		var colorBlend = new VkPipelineColorBlendStateCreateInfo
		{
			sType = VkStructureType.PipelineColorBlendStateCreateInfo,
			attachmentCount = (uint)colorFormats.Length,
			pAttachments = blends,
		};

		// The state each part owns that a command list sets (RenderStateBits), viewport and scissor, depth bias and the
		// stencil reference
		var dynamicStates = stackalloc int[14];
		var dynamicCount = 0u;
		if ( preRasterizationPart )
		{
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicViewport;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicScissor;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicDepthBias;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicCullMode;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicFrontFace;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicDepthBiasEnable;
		}

		if ( fragmentPart )
		{
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicDepthTestEnable;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicDepthWriteEnable;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicDepthCompareOp;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicStencilTestEnable;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicStencilOp;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicStencilCompareMask;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicStencilWriteMask;
			dynamicStates[dynamicCount++] = Vulkan.Vk.DynamicStencilReference;
		}

		var dynamic = new VkPipelineDynamicStateCreateInfo { sType = VkStructureType.PipelineDynamicStateCreateInfo, dynamicStateCount = dynamicCount, pDynamicStates = dynamicStates };

		// Formats belong to the output part; shader parts render to whatever the output part says.
		var depthFormat = outputPart ? VkFormatOf( info.DepthFormat ) : VkFormat.Undefined;
		var rendering = new VkPipelineRenderingCreateInfo
		{
			sType = VkStructureType.PipelineRenderingCreateInfo,
			colorAttachmentCount = outputPart ? (uint)colorFormats.Length : 0,
			pColorAttachmentFormats = vkColorFormats,
			depthAttachmentFormat = depthFormat,
			stencilAttachmentFormat = outputPart && info.DepthFormat.HasStencil() ? depthFormat : VkFormat.Undefined,
		};

		var libraryParts = new VkGraphicsPipelineLibraryCreateInfoEXT { sType = VkStructureType.GraphicsPipelineLibraryCreateInfoExt, flags = (uint)parts };
		void* next = &rendering;

		if ( library )
		{
			libraryParts.pNext = next;
			next = &libraryParts;
			flags |= Vulkan.Vk.PipelineCreateLibrary | Vulkan.Vk.PipelineCreateRetainLinkTimeOptimizationInfo;
		}

		var create = new VkGraphicsPipelineCreateInfo
		{
			sType = VkStructureType.GraphicsPipelineCreateInfo,
			pNext = next,
			stageCount = stageCount,
			pStages = stageCount > 0 ? stages : null,
			pVertexInputState = vertexInputPart && !meshPipeline ? &vertexInput : null,
			pInputAssemblyState = vertexInputPart && !meshPipeline ? &inputAssembly : null,
			pViewportState = preRasterizationPart ? &viewport : null,
			pRasterizationState = preRasterizationPart ? &raster : null,
			pMultisampleState = outputPart ? &multisample : null,
			pDepthStencilState = fragmentPart ? &depthStencil : null,
			pColorBlendState = outputPart ? &colorBlend : null,
			pDynamicState = dynamicCount > 0 ? &dynamic : null,
			layout = preRasterizationPart || fragmentPart ? layout : 0,
			basePipelineIndex = -1,
			flags = flags,
		};

		return CreateNativeGraphics( &create, info.Name, linked: false );
	}

	ulong CreateNativeGraphics( VkGraphicsPipelineCreateInfo* create, string name, bool linked )
	{
		ulong pipeline;
		using ( Enter( "vkCreateGraphicsPipelines" ) ) using ( InCall( linked ? "vkCreateGraphicsPipelines (link libraries)"u8 : "vkCreateGraphicsPipelines"u8, name ) )
			Check( Vk.vkCreateGraphicsPipelines( Vk.Device, pipelineCache, 1, create, null, &pipeline ), $"vkCreateGraphicsPipelines ({name ?? "link"})" );
		return pipeline;
	}

	//
	// Optimised links, made on background threads and swapped in
	//

	/// <summary>
	/// Whether pipelines whose pixel shader discards are linked optimised from the start rather than fast linked first: AMD's
	/// driver (26.10.1 on the 7900 XTX) draws the pixels such a shader discards when a pipeline is linked from libraries
	/// without link-time optimisation, with the discard as OpDemoteToHelperInvocation, and as OpKill with derivatives taken
	/// after it (a fading object's dither drew solid until its optimised link was in). On with AMD's drivers. A pipeline that
	/// skips its draws until ready is linked so on the builder threads, never where it's asked for.
	/// </summary>
	internal bool LinksDiscardsOptimised { get; set; }

	/// <summary>Whether a pipeline is linked optimised at once instead of fast linked first (<see cref="LinksDiscardsOptimised"/>).</summary>
	bool LinksOptimisedAtOnce( in GraphicsPipelineInfo info ) => linksAllOptimised || LinksDiscardsOptimised && info.FragmentShader.IsValid && Shaders.Get( info.FragmentShader.Index, info.FragmentShader.Generation ).Discards;

	/// <summary>Every pipeline linked optimised at once, never fast linked (<c>BOREALIS_LINK_OPTIMISED=1</c>), to tell a driver's fast links from its optimised ones.</summary>
	static readonly bool linksAllOptimised = Environment.GetEnvironmentVariable( "BOREALIS_LINK_OPTIMISED" ) == "1";

	/// <summary>
	/// Whether a pipeline linked optimised at once (<see cref="LinksDiscardsOptimised"/>) is made whole instead, as its parts
	/// aren't all made: an optimised link compiles the whole pipeline again after its parts were compiled, so making it
	/// whole takes one compile where making the parts and linking them took two (each 3-10 s for a map's pixel shaders on an
	/// RX 5700 XT with empty caches). Its parts are made only for pipelines that fast link them. <c>BOREALIS_DISCARD_WHOLE=0</c>
	/// links it from parts, to compare.
	/// </summary>
	bool MakesWholeAtOnce( in GraphicsPipelineInfo info, ulong layout ) => makesWholeAtOnce && UsesLibraries( info ) && !linksAllOptimised && LinksOptimisedAtOnce( info ) && !PartsReady( info, layout );

	static readonly bool makesWholeAtOnce = Environment.GetEnvironmentVariable( "BOREALIS_DISCARD_WHOLE" ) != "0";

	int wholeMade;
	long wholeTicks;

	/// <summary>Pipelines made whole instead of linked optimised at once from parts not made yet (<see cref="LinksDiscardsOptimised"/>), and the milliseconds making them.</summary>
	public (int Made, double Ms) WholeAtOnceCreation => (Volatile.Read( ref wholeMade ), Volatile.Read( ref wholeTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

	ulong MakeWholeAtOnce( in GraphicsPipelineInfo info, ulong layout )
	{
		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		var pipeline = MakeGraphics( info, layout, 0 );
		Interlocked.Add( ref wholeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
		Interlocked.Increment( ref wholeMade );
		return pipeline;
	}

	/// <summary>Whether SPIR-V has an instruction that discards: OpKill, OpTerminateInvocation or OpDemoteToHelperInvocation.</summary>
	internal static bool Discards( ReadOnlySpan<byte> spirv )
	{
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv );
		for ( int i = 5; i < words.Length; )
		{
			var count = (int)(words[i] >> 16);
			if ( (words[i] & 0xFFFF) is 252 or 4416 or 5380 ) return true;
			i += Math.Max( count, 1 );
		}

		return false;
	}

	static readonly bool optimiseLinksByDefault = Environment.GetEnvironmentVariable( "BOREALIS_OPTIMISED_LINKS" ) != "0";

	/// <summary>
	/// Whether fast links are replaced by optimised ones; <c>BOREALIS_OPTIMISED_LINKS=0</c> keeps the fast ones, to compare,
	/// and tests turn it off to check what a pipeline draws before its optimised link is in.
	/// </summary>
	internal bool OptimisesLinks { get; set; } = optimiseLinksByDefault;

	SharedPipelineLink AcquireLink( LinkedParts parts, ulong layout, bool optimised )
	{
		var key = new PipelineLinkKey( parts.VertexInput, parts.PreRasterization, parts.Fragment, parts.Output, layout, optimised );
		SharedPipelineLink link;
		lock ( partLock )
		{
			if ( sharedLinks.TryGetValue( key, out link ) )
			{
				ReleaseParts( parts );
				link.Users++;
				while ( !link.Ready ) Monitor.Wait( partLock );
				if ( link.Failure is { } failure ) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( failure );
				return link;
			}
			sharedLinks.Add( key, link = new SharedPipelineLink( key, parts ) );
		}

		ulong pipeline = 0;
		try
		{
			pipeline = LinkInitial( parts, layout, optimised );
			SetName( VkObjectType.Pipeline, pipeline, parts.Name );
		}
		catch ( Exception failure )
		{
			if ( pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, pipeline, null );
			lock ( partLock )
			{
				sharedLinks.Remove( key );
				ReleaseParts( parts );
				link.Failure = failure;
				link.Ready = true;
				Monitor.PulseAll( partLock );
			}
			throw;
		}

		lock ( partLock )
		{
			link.Pipeline = pipeline;
			link.Ready = true;
			Monitor.PulseAll( partLock );
		}
		if ( !optimised ) QueueOptimise( link );
		return link;
	}

	void ReleaseLink( SharedPipelineLink link )
	{
		lock ( partLock )
		{
			if ( --link.Users != 0 ) return;
			sharedLinks.Remove( link.Key );
			Defer( () =>
			{
				Vk.vkDestroyPipeline( Vk.Device, link.Pipeline, null );
				ReleaseParts( link.Parts );
			} );
		}
	}

	void QueueOptimise( SharedPipelineLink link )
	{
		if ( !OptimisesLinks ) return;
		lock ( partLock ) Use( link.Parts );
		lock ( optimiseQueue )
		{
			if ( stopOptimising )
			{
				ReleaseParts( link.Parts );
				return;
			}

			optimiseQueue.Enqueue( link );
			if ( optimisers is null )
			{
				// Few, and at the lowest priority: they compete with the work making first frames, not the frame
				optimisers = new Thread[Math.Clamp( Environment.ProcessorCount / 4, 1, 4 )];
				for ( int i = 0; i < optimisers.Length; i++ )
				{
					// Below the builders too: a pipeline a draw skips matters more than a faster one that draws
					optimisers[i] = new Thread( Optimise ) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = $"Borealis.Gpu optimised links {i}" };
					optimisers[i].Start();
				}
			}

			Monitor.Pulse( optimiseQueue );
		}
	}

	void Optimise()
	{
		// Lowest does nothing on Linux
		ThreadNice.LowerCurrent( ThreadNice.Lowest );

		while ( true )
		{
			SharedPipelineLink job;
			lock ( optimiseQueue )
			{
				while ( optimiseQueue.Count == 0 && !stopOptimising ) Monitor.Wait( optimiseQueue );
				if ( stopOptimising ) return;
				job = optimiseQueue.Dequeue();
				optimising++;
			}

			ulong made = 0;
			var started = System.Diagnostics.Stopwatch.GetTimestamp();
			try
			{
				if ( Volatile.Read( ref job.Users ) != 0 )
				{
					using ( Zone( ZonePipeline ) ) made = Link( job.Parts, job.Key.Layout, optimise: true );
					SetName( VkObjectType.Pipeline, made, job.Parts.Name );
				}
				else
				{
					lock ( partTiming ) optimisesCancelled++;
				}
			}
			catch ( GpuException e )
			{
				lock ( partTiming ) optimisesFailed++;
				// The fast link stays
				message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.OptimisedLinkFailed", $"{job.Parts.Name}: {e.Message}; its fast link stays" ) );
			}

			var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;

			lock ( partLock )
			{
				if ( made != 0 && job.Users != 0 )
				{
					// Lists recording now may have bound the fast one: it goes with this frame's garbage
					var fast = job.Pipeline;
					Volatile.Write( ref job.Pipeline, made );
					job.Optimised = true;
					Defer( () => Vk.vkDestroyPipeline( Vk.Device, fast, null ) );
					lock ( partTiming )
					{
						optimiseTicks += ticks;
						optimisedMade++;
					}
				}
				else if ( made != 0 )
				{
					lock ( partTiming ) optimisesCancelled++;
					// Destroyed while it was made: nothing ever bound this one
					Vk.vkDestroyPipeline( Vk.Device, made, null );
				}

				ReleaseParts( job.Parts );
			}

			lock ( optimiseQueue )
			{
				optimising--;
				Monitor.PulseAll( optimiseQueue );
			}
		}
	}

	/// <summary>Stop the background threads, finishing the links they're making; links still queued aren't made.</summary>
	void StopOptimising()
	{
		Thread[] threads;
		lock ( optimiseQueue )
		{
			stopOptimising = true;
			threads = optimisers;
			Monitor.PulseAll( optimiseQueue );
		}

		foreach ( var thread in threads ?? [] ) thread.Join();

		lock ( optimiseQueue )
		{
			lock ( partLock )
			{
				while ( optimiseQueue.TryDequeue( out var job ) )
				{
					lock ( partTiming ) optimisesCancelled++;
					ReleaseParts( job.Parts );
				}
			}

			optimising = 0;
			Monitor.PulseAll( optimiseQueue );
		}
	}

	//
	// Part lifetimes: a part goes once its shader has and no pipeline uses it. Under the parts' lock
	//

	void Use( LinkedParts parts )
	{
		if ( parts.VertexInput is not null ) parts.VertexInput.Users++;
		parts.PreRasterization.Users++;
		parts.Fragment.Users++;
		parts.Output.Users++;
	}

	void ReleaseParts( LinkedParts parts )
	{
		lock ( partLock )
		{
			if ( parts.VertexInput is not null ) Release( parts.VertexInput );
			Release( parts.PreRasterization );
			Release( parts.Fragment );
			Release( parts.Output );
		}
	}

	void Release( PipelinePart part )
	{
		part.Users--;
		if ( part.Dropped && part.Users == 0 && part.Ready ) DestroyPart( part );
	}

	void DestroyPart( PipelinePart part )
	{
		if ( part.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, part.Pipeline, null );
		part.Pipeline = 0;
	}

	// Modules alive per SPIR-V hash: the parts made from it go when the last one does
	readonly Dictionary<UInt128, int> modulesAlive = new();

	/// <summary>A module was made: the first alive with its SPIR-V queues the part manifest's parts for it.</summary>
	void ShaderMade( ShaderHandle shader, UInt128 hash, ReadOnlySpan<byte> spirv )
	{
		int alive;
		lock ( partLock )
		{
			modulesAlive.TryGetValue( hash, out alive );
			modulesAlive[hash] = ++alive;
		}

		if ( alive == 1 ) QueueRecordedParts( shader, hash, spirv );
	}

	/// <summary>
	/// A module was destroyed: when it was the last alive with its SPIR-V, the parts made from it are forgotten, each going
	/// when the pipelines linked from it have. Under <see cref="partLock"/>.
	/// </summary>
	void DropParts( UInt128 shader )
	{
		if ( !pipelineLibraries ) return;
		if ( modulesAlive.TryGetValue( shader, out var alive ) && alive > 1 )
		{
			modulesAlive[shader] = alive - 1;
			return;
		}

		modulesAlive.Remove( shader );
		if ( !partsByShader.Remove( shader, out var dropped ) ) return;
		foreach ( var part in dropped )
		{
			var cache = part.Kind == (uint)PipelineParts.PreRasterization ? preRasterizationParts : fragmentParts;
			cache.Remove( part.Key );
			UnindexPart( part.Shader, part );
			UnindexPart( part.Task, part );
			part.Dropped = true;
			if ( part.Users == 0 && part.Ready ) DestroyPart( part );
		}
	}

	void IndexPart( UInt128 shader, PipelinePart part )
	{
		if ( shader == 0 ) return;
		if ( !partsByShader.TryGetValue( shader, out var parts ) ) partsByShader.Add( shader, parts = new() );
		parts.Add( part );
	}

	void UnindexPart( UInt128 shader, PipelinePart part )
	{
		if ( shader == 0 || !partsByShader.TryGetValue( shader, out var parts ) ) return;
		parts.Remove( part );
		if ( parts.Count == 0 ) partsByShader.Remove( shader );
	}

	/// <summary>At shutdown, after the pipelines: every part still alive.</summary>
	void DestroyParts()
	{
		StopBuilding();
		StopOptimising();
		DestroyComputeAhead();
		DestroyWholeWarm();
		var alive = new HashSet<PipelinePart>();
		foreach ( var cache in (ReadOnlySpan<Dictionary<PartKey, PipelinePart>>)[vertexInputParts, preRasterizationParts, fragmentParts, outputParts] )
		{
			alive.UnionWith( cache.Values );
			cache.Clear();
		}
		partsByShader.Clear();

		foreach ( var link in sharedLinks.Values )
		{
			Vk.vkDestroyPipeline( Vk.Device, link.Pipeline, null );
			var parts = link.Parts;
			if ( parts.VertexInput is not null ) alive.Add( parts.VertexInput );
			alive.Add( parts.PreRasterization );
			alive.Add( parts.Fragment );
			alive.Add( parts.Output );
		}
		sharedLinks.Clear();

		foreach ( var part in alive ) DestroyPart( part );
	}
}

/// <summary>What pipeline libraries made (<see cref="Device.PipelineLibraryCreation"/>).</summary>
public readonly record struct PipelineLibraryStats( int Parts, double PartMs, int Links, double LinkMs, int Optimised, double OptimiseMs, int Pending )
{
	/// <summary>Native part creation attempts that failed.</summary>
	public int PartsFailed { get; init; }
	/// <summary>Initial links that failed.</summary>
	public int LinksFailed { get; init; }
	/// <summary>Background optimized links that failed.</summary>
	public int OptimisesFailed { get; init; }
	/// <summary>Background links skipped or discarded when their pipeline no longer had an owner.</summary>
	public int OptimisesCancelled { get; init; }
}

/// <summary>Parts made from guesses (<see cref="Device.PartGuesses"/>) and how many of them a pipeline linked.</summary>
public readonly record struct PartGuessStats( int Made, int Used )
{
	/// <summary>Guessed parts nothing linked (so far).</summary>
	public int Wasted => Made - Used;
}
