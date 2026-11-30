using Borealis.Gpu;
using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>
/// Models loaded without holding up the frame (<see cref="LoadModelAsync"/>): a model's file, its materials' files and their
/// textures are read and decoded on workers, then its buffers, materials and textures are made on the caller's thread, a
/// few each frame within <see cref="LoadBudgetMs"/>. <see cref="LoadModel"/> still loads at once, for what must be there
/// (the lab, tests, and anything that measures).
/// </summary>
public sealed partial class BackendDevice
{
	readonly ConcurrentDictionary<string, ModelReadRequest> modelReads = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, (MaterialFile File, bool Found, (int, long) Version, int Revision, long ReadAt)> readMaterials = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, int> materialReadRevisions = new( StringComparer.OrdinalIgnoreCase );

	// A texture read ahead and anything made for it on a worker, under loadedTextures' lock.
	sealed class AheadTexture
	{
		public TextureFile File;
		public Borealis.Gpu.TextureHandle Image;
		public Borealis.Gpu.BufferHandle Staged;
		public InvalidDataException Error;
		public (int, long) Version;
		public long ReadAt;
		public bool Whole;
		public int Mip = -1, Slice, Row;
		public int Z;
		public long StagingOffset;
		public bool Uploaded;
		public long DecodeBytes;
		public long ReadCharge;
		public bool HoldingImage;
		public long RequestedAt;
	}

	readonly Dictionary<string, AheadTexture> readTextures = new( StringComparer.OrdinalIgnoreCase );

	long readAheadBytes;
	long reservedReadAhead;
	readonly ConcurrentDictionary<string, byte> textureReadDemand = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Bytes of the mips of textures read ahead that nothing has made yet, for stats.</summary>
	internal long ReadAheadBytes => Volatile.Read( ref readAheadBytes );

	/// <summary>The most <see cref="ReadAheadBytes"/> at once so far, for stats.</summary>
	internal long PeakReadAheadBytes { get; private set; }

	const long SingleReadAheadMaxBytes = 128L << 20;

	/// <summary>
	/// Host bytes textures may reserve or hold during read-ahead before another read waits (<see cref="ReadAheadWaitMs"/>).
	/// 0 removes the shared limit; an individual read is always limited to at most 128 MiB.
	/// </summary>
	public static long ReadAheadMaxBytes { get; set; } = SingleReadAheadMaxBytes;

	/// <summary>Delay before a required read can evict speculative payloads to reclaim its admission.</summary>
	public static int ReadAheadWaitMs { get; set; } = 250;

	// Reserve decoded memory before decoding, not after all active workers have already made their payloads.
	async Task<bool> ReserveReadAhead( string path, long bytes, bool refresh = false )
	{
		var start = Stopwatch.GetTimestamp();
		while ( !workItems.IsClosed )
		{
			lock ( loadedTextures )
			{
				var stamp = Stopwatch.GetTimestamp();
				var cap = ReadAheadMaxBytes;
				var singleLimit = cap > 0 ? Math.Min( cap, SingleReadAheadMaxBytes ) : SingleReadAheadMaxBytes;
				if ( bytes > singleLimit )
					throw new InvalidDataException( $"Texture read-ahead needs {bytes} host bytes, exceeding the {singleLimit}-byte limit" );
				var room = cap > 0 ? cap - bytes : 0;
				var urgent = refresh || textureReadDemand.ContainsKey( path );
				if ( urgent && cap > 0 && Stopwatch.GetElapsedTime( start, stamp ).TotalMilliseconds >= ReadAheadWaitMs && readAheadBytes + reservedReadAhead > room )
				{
					foreach ( var (key, old) in readTextures )
					{
						// An unfinished upload, or a texture requested in this frame, must not start over.
						if ( old.Mip >= 0 || old.RequestedAt != 0 && Stopwatch.GetElapsedTime( old.RequestedAt, stamp ).TotalSeconds < 1 ) continue;
						readTextures.Remove( key );
						CountAhead( old, -1 );
						ReleaseAhead( old );
						if ( readAheadBytes + reservedReadAhead <= room ) break;
					}
				}
				if ( cap <= 0 || (urgent || textureReadDemand.IsEmpty) && readAheadBytes + reservedReadAhead <= room )
				{
					reservedReadAhead += bytes;
					return true;
				}
				if ( !urgent && Stopwatch.GetElapsedTime( start, stamp ).TotalMilliseconds >= ReadAheadWaitMs ) return false;
			}
			await Task.Delay( 10 ).ConfigureAwait( false );
		}
		return false;
	}

	// A texture read ahead joins readTextures (sign 1) or leaves it (-1), under loadedTextures' lock: its pooled mips (the image
	// and staging its worker made are held in the upload budget from before they're made until they're used or destroyed)
	void CountAhead( AheadTexture ahead, int sign )
	{
		if ( sign > 0 ) ahead.DecodeBytes = ahead.File?.HeldBytes ?? 0;
		var bytes = readAheadBytes + sign * ahead.DecodeBytes;
		if ( sign < 0 ) ahead.DecodeBytes = 0;
		Volatile.Write( ref readAheadBytes, bytes );
		if ( bytes > PeakReadAheadBytes ) PeakReadAheadBytes = bytes;
	}

	/// <summary>
	/// Read-ahead data is kept through the build backlog, but not indefinitely if nothing loads its exact path: this many
	/// seconds. For tests.
	/// </summary>
	internal static double ReadAheadSeconds { get; set; } = 30;

	void FreeIdleReadAhead()
	{
		var due = Stopwatch.GetTimestamp() - (long)(ReadAheadSeconds * Stopwatch.Frequency);
		foreach ( var entry in readMaterials )
		{
			if ( entry.Value.ReadAt <= due ) readMaterials.TryRemove( entry );
		}

		lock ( loadedTextures )
		{
			foreach ( var (path, ahead) in readTextures )
			{
				if ( ahead.ReadAt > due ) continue;
				readTextures.Remove( path );
				CountAhead( ahead, -1 );
				ReleaseAhead( ahead );
			}
		}

		foreach ( var (key, candidate) in modelBuilds )
		{
			if ( candidate.Used > due ) continue;
			candidate.Builder.Dispose();
			modelBuilds.Remove( key );
		}

		FreeUnmadeModelReads( due );
	}

	// Model reads no model was made from, by when they were first seen so, and the paths of the models made (reused)
	readonly Dictionary<string, long> unmadeReads = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> madePaths = new( StringComparer.OrdinalIgnoreCase );
	int madeCapacity;

	// Model reads begun and models made or freed, counted; the count the last look at the reads saw, and whether a read was
	// still going then. A look with nothing new to see is skipped: it walked every made model and every read each frame
	int modelReadChanges, modelReadsSeen = -1;
	bool modelReadsOpen;

	/// <summary>
	/// Let go of model reads nothing has made a model from for <see cref="ReadAheadSeconds"/>: a map left while its models were
	/// still being made (328 MiB of Construct's vertices and indices stayed at the menu for good), or a model read for its file
	/// alone (a trace's, an aggregate's draw calls). A made model's read goes when it's freed; these only went with the device.
	/// The next ask reads it again. On the frame's thread, as <see cref="LoadModelAsync"/>.
	/// </summary>
	void FreeUnmadeModelReads( long due )
	{
		if ( modelReads.IsEmpty && unmadeReads.Count == 0 ) return;

		// Unchanged since the last look: no read began or ended, no model was made or freed, and none waits its time out
		var changes = Volatile.Read( ref modelReadChanges );
		if ( unmadeReads.Count == 0 && !modelReadsOpen && changes == modelReadsSeen ) return;
		(modelReadsSeen, modelReadsOpen) = (changes, false);

		madePaths.Clear();
		foreach ( var key in streamedModels.Keys ) madePaths.Add( key.Path );

		var now = Stopwatch.GetTimestamp();
		foreach ( var (path, queued) in modelReads )
		{
			// A mount can change while a caller queues a read or while this frame is sweeping.
			if ( queued.MountVersion != modelMountVersion )
			{
				if ( queued.MountVersion != Content.MapMountVersion ) modelReads.TryRemove( KeyValuePair.Create( path, queued ) );
				continue;
			}

			if ( !queued.IsValueCreated ) continue;
			var read = queued.Value;
			if ( !read.IsCompleted )
			{
				modelReadsOpen = true;
				continue;
			}

			if ( madePaths.Contains( path ) ) continue;
			if ( !unmadeReads.TryGetValue( path, out var since ) ) unmadeReads[path] = now;
			else if ( since <= due ) modelReads.TryRemove( KeyValuePair.Create( path, queued ) );
		}

		// Forget those made since, or gone
		foreach ( var path in unmadeReads.Keys )
		{
			if ( madePaths.Contains( path ) || !modelReads.ContainsKey( path ) ) unmadeReads.Remove( path );
		}
	}

	/// <summary>
	/// A whole texture read ahead (<see cref="LoadTextureAsync"/>, a map's lightmaps, a model's texture that doesn't stream)
	/// of at least this many bytes has its image made on the worker too: the driver's allocation for one takes milliseconds,
	/// and a map's lightmaps took 100 ms of a frame. 0 makes none ahead. For comparisons.
	/// </summary>
	public static long ImageAheadBytes { get; set; } = 1 << 20;

	/// <summary>
	/// An image made ahead (<see cref="ImageAheadBytes"/>) whose top mip is at least this many bytes has its mips copied
	/// into an upload buffer of its own on the worker too, so the frame that makes it only records copies: written there, a
	/// mip larger than an upload page took an upload allocation of its own, about 20 ms each, and Construct's lightmaps took
	/// 96 ms of a frame after its load. 0 stages none. For comparisons.
	/// </summary>
	public static long StageAheadBytes { get; set; } = 4 << 20;
	readonly Dictionary<(string Path, ulong Groups), RenderMesh> streamedModels = new( new StreamedModelKeyComparer() );

	sealed class StreamedModelKeyComparer : IEqualityComparer<(string Path, ulong Groups)>
	{
		public bool Equals( (string Path, ulong Groups) a, (string Path, ulong Groups) b )
			=> a.Groups == b.Groups && StringComparer.OrdinalIgnoreCase.Equals( a.Path, b.Path );

		public int GetHashCode( (string Path, ulong Groups) key )
			=> HashCode.Combine( StringComparer.OrdinalIgnoreCase.GetHashCode( key.Path ), key.Groups );
	}
	int readsPending;
	ulong loadFrame, budgetFrame;
	long budgetEnd;

	/// <summary>
	/// Whether whoever asks for models here (the game window's mirror) loads them with <see cref="LoadModelAsync"/> rather
	/// than <see cref="LoadModel"/>.
	/// </summary>
	public bool AsyncModels { get; set; }

	/// <summary>
	/// Whether material textures stream (<see cref="TextureStreamer"/>): made from their tails, with the mips their draws
	/// ask for read and swapped in later, within video memory's room. Set before loading anything.
	/// </summary>
	public bool StreamTextures { get; set; }

	/// <summary>A budget in bytes for streamed textures, or 0 for as much as video memory has room for.</summary>
	public long TextureBudgetBytes
	{
		get => Streamer.BudgetBytes;
		set => Streamer.BudgetBytes = value;
	}

	/// <summary>
	/// The largest side a streamed texture's mips may have, or 0 for any: the texture quality's
	/// <c>r_texture_stream_max_resolution</c>. Textures that hold finer mips give them back.
	/// </summary>
	public int TextureMaxSide
	{
		get => Streamer.MaxSide;
		set => Streamer.MaxSide = value;
	}

	TextureStreamer streamer;

	/// <summary>Textures of this device disposed so far (<see cref="BackendTexture.Dispose"/>, any thread): the streamer looks for disposed ones when it moves.</summary>
	internal int TexturesDisposed;

	// Made once whichever thread asks first: the engine's texture loads keep their images with it from workers too
	internal TextureStreamer Streamer => Volatile.Read( ref streamer ) ?? MakeStreamer();

	TextureStreamer MakeStreamer()
	{
		Interlocked.CompareExchange( ref streamer, new TextureStreamer( this ) { Loading = loading, CopyResidentMips = !HasSwitch( "-borealisgpu-nomipcopy" ) }, null );
		return streamer;
	}

	internal override bool StreamsTextures => StreamTextures;

	internal override void AddTextureSizes( ITextureSizeSource source )
	{
		if ( StreamTextures ) Streamer.AddSource( source );
	}

	internal override void RemoveTextureSizes( ITextureSizeSource source ) => streamer?.RemoveSource( source );

	/// <summary>
	/// Whether streamed textures still want mips they don't hold and have room for, or have builds in flight. What
	/// measures or compares frames waits until it's false, as for <see cref="LoadingModels"/>.
	/// </summary>
	public bool StreamingTextures => streamer is { } s && (s.Waiting > 0 || s.PendingPublishes > 0);

	/// <summary>Streamed textures, for the window's stats: how many, their bytes now and at the mips they want, builds in flight.</summary>
	public string DescribeStreaming() => streamer is not { } s ? null
		: $"streamed textures {s.Count}, {s.ResidentBytes >> 20} MiB resident, {s.WantedBytes >> 20} MiB wanted, {s.BuildsInFlight} building, {s.GivenBack} given back";

	/// <summary>Streamed textures' bytes now and at the mips they want, and builds in flight; null when nothing streams.</summary>
	public (long Resident, long Wanted, int Building)? StreamingStats => streamer is { } s ? (s.ResidentBytes, s.WantedBytes, s.BuildsInFlight) : null;

	/// <summary>
	/// An ask for <paramref name="size"/> texels of one texture (the engine's <c>Texture.MarkUsed</c>), as a draw of its
	/// material asks; nothing for a texture that doesn't stream. Any thread.
	/// </summary>
	internal void AskTexture( GpuTexture texture, int size )
	{
		if ( streamer is not { } s || texture is not BackendTexture { Stream: { } stream } ) return;
		stream.Asks.Ask( s, size );
	}

	/// <summary>A draw's texture size (<c>TextureSizes</c>) for its material's streamed textures, from any recording thread.</summary>
	internal void AskTextures( GpuMaterial material, int size )
	{
		if ( streamer is not { } s ) return;
		switch ( material )
		{
			case BackendMaterial m: m.Asks.Ask( s, size ); break;
			case SurfaceMaterial m: m.Asks.Ask( s, size ); break;
		}
	}

	/// <summary>
	/// Main thread time each frame may spend making models whose files have been read (<see cref="LoadModelAsync"/>), at
	/// least: while frames are slower (a map loading), up to <see cref="LoadBudgetShare"/> of the last one.
	/// </summary>
	public double LoadBudgetMs { get; set; } = 6;

	/// <summary>
	/// The share of the last frame's time the next may spend making models, up to <see cref="LoadBudgetMaxMs"/>, when that's
	/// more than <see cref="LoadBudgetMs"/>; the upload budget grows with it. A map's models arrive while its first frames are
	/// slow anyway, and a fast frame's budget would spread them over many seconds.
	/// </summary>
	public double LoadBudgetShare { get; set; } = 0.25;

	/// <summary>The most main thread time a frame spends making models, however slow the last one was.</summary>
	public double LoadBudgetMaxMs { get; set; } = 32;

	long lastFrameStart, lastFrameTicks;

	/// <summary>
	/// Bytes of buffers and textures each frame may upload for what <see cref="LoadModelAsync"/> and
	/// <see cref="LoadTextureAsync"/> make, so the GPU isn't held up copying a whole map in one frame.
	/// </summary>
	public long LoadUploadBytes { get; set; } = 32 << 20;

	/// <summary>
	/// Whether a loading screen hides the frames (the host says so each frame): nobody watches them, so what's read is made
	/// within <see cref="LoadingBudgetMs"/> and <see cref="LoadingUploadBytes"/> a frame instead, and textures stream faster
	/// (<see cref="TextureStreamer.Loading"/>). A map's models are then made before its first frame, as native makes them in
	/// its load, rather than over the seconds after it. As a load starts, its meshes start new geometry pages
	/// (<see cref="GpuDrivenTables.StartNewPages"/>), so they go with it, and the compute pipelines its first frames make
	/// whatever the map are queued (<see cref="QueueLoadPipelines"/>).
	/// </summary>
	public bool Loading
	{
		get => loading;
		set
		{
			// A load starts when it was off for more than the frame start between the host's two calls (the frame's start says no
			// load is showing, then a scene not shown yet is loaded ahead): set each frame that way, every frame started new
			// pages and queued the load's pipelines again, for the whole of a map added without a loading screen
			if ( value && !loading && (loadingEndedFrame is not { } ended || loadFrame > ended + 1) )
			{
				gpuDrivenTables?.StartNewPages();
				QueueLoadPipelines();
			}

			if ( !value && loading ) loadingEndedFrame = loadFrame;
			loading = value;
			if ( streamer is { } textures ) textures.Loading = value;
			Gpu.HoldRelocation = value;
			Gpu.BuildersYield = !value;
		}
	}

	bool loading;

	// The frame (loadFrame) the last load ended in, if one has
	ulong? loadingEndedFrame;

	/// <summary>Main thread time a frame behind a loading screen may spend making models (<see cref="Loading"/>).</summary>
	public double LoadingBudgetMs { get; set; } = 100;

	/// <summary>Bytes a frame behind a loading screen may upload for what's made (<see cref="Loading"/>).</summary>
	public long LoadingUploadBytes { get; set; } = 256 << 20;

	/// <summary>Models still being read on workers for <see cref="LoadModelAsync"/>.</summary>
	public int ModelReadsPending => Volatile.Read( ref readsPending );

	/// <summary>
	/// Whether models are still loading: being read, or asked for in the last two frames and not made yet. What measures or
	/// compares frames waits until it's false.
	/// </summary>
	public bool LoadingModels => ModelReadsPending > 0 || pendingFrame + 2 > loadFrame;

	/// <summary>
	/// Whether shaders and pipelines the frames asked for are still being made on workers: pass module stages, surfaces,
	/// pipelines whose draws are skipped until they're ready, and those a load queues ahead (<see cref="QueueLoadPipelines"/>).
	/// A load waits behind its loading screen until it's false, as for <see cref="LoadingModels"/>, so the first frame it
	/// shows compiles nothing.
	/// </summary>
	public bool CompilingShaders => Passes.Compiling > 0 || (surfaces?.Compiling ?? 0) > 0 || Gpu.DeferredPipelines.Pending > 0 || LoadPipelinesPending;

	/// <summary>The time between the last two frames' starts, for the load budget.</summary>
	void TimeFrame()
	{
		var now = Stopwatch.GetTimestamp();
		lastFrameTicks = lastFrameStart == 0 ? 0 : now - lastFrameStart;
		lastFrameStart = now;
	}

	ulong pendingFrame;

	/// <summary>
	/// Where content reads run (models, their materials and textures, streamed mips): the thread pool, at most a core's worth
	/// at once. Started one task each, a map's thousands of reads grew the pool to hundreds of threads that slowed each other
	/// and the main thread.
	/// </summary>
	internal static TaskScheduler Reads { get; } = new ConcurrentExclusiveSchedulerPair( TaskScheduler.Default, Math.Max( Environment.ProcessorCount - 2, 2 ) ).ConcurrentScheduler;

	/// <summary>Run a content read on <see cref="Reads"/>.</summary>
	internal static Task<T> Read<T>( Func<T> read ) => Task.Factory.StartNew( read, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Reads );

	/// <summary>Run a content read on <see cref="Reads"/>, with its state passed rather than captured.</summary>
	internal static Task<T> Read<T>( Func<object, T> read, object state ) => Task.Factory.StartNew( read, state, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Reads );

	/// <summary>
	/// A model as <see cref="LoadModel"/> makes it (every mesh group in <paramref name="meshGroups"/>, the default material
	/// group), without waiting: while its files are read on a worker, or once this frame's <see cref="LoadBudgetMs"/> is
	/// spent, it's null with <paramref name="pending"/> set; ask again later. Null without pending when there's no compiled
	/// model. Call on one thread at a time.
	/// </summary>
	/// <remarks>
	/// Without <paramref name="pin"/> the caller holds the model it gets (<see cref="HoldModel"/>) and it's freed once nothing
	/// holds it (<see cref="ReleaseModel"/>), as a world's mirror does. A pinned model stays until its cache entry is invalidated.
	/// </remarks>
	public RenderMesh LoadModelAsync( string path, ulong meshGroups, out bool pending, bool pin = true )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		var mount = Content.MapMountVersion;
		RefreshModelMount( mount );

		if ( streamedModels.TryGetValue( (path, meshGroups), out var made ) )
		{
			if ( pin && made is not null ) PinModel( made );
			return made;
		}

		// A model whose file wasn't there is looked for again once the content changes or its wait is over
		if ( missingModels.Count > 0 && missingModels.TryGetValue( path, out var missing ) && missing.Content == Content.Version && Stopwatch.GetTimestamp() < missing.RetryAt )
			return null;

		var queued = RequestModelRead( path );
		var read = queued.Value;
		if ( !read.IsCompleted || queued.MountVersion != mount || Content.MapMountVersion != mount )
			return ModelPending( out pending );

		if ( !read.IsCompletedSuccessfully || read.Result is not { } file )
		{
			Missing( path, queued );
			return null;
		}

		if ( missingModels.Count > 0 ) missingModels.Remove( path );

		if ( !TryMakeModel<object>( read, file, meshGroups, false, true, null, null, out made ) )
			return ModelPending( out pending );

		streamedModels[(path, meshGroups)] = made;

		// The made paths' set (FreeUnmadeModelReads) grows with the models, doubling, as a load makes them: grown in its first sweep
		// after the load, it was a set the size of the map's models made in the frame the loading screen went
		if ( streamedModels.Count > madeCapacity ) madeCapacity = madePaths.EnsureCapacity( streamedModels.Count * 2 );
		Interlocked.Increment( ref modelReadChanges );
		if ( made is not null )
		{
			lock ( modelLives ) modelLives[made] = new ModelLife { Key = (path, meshGroups), Mesh = made, Model = made.Geometry as BackendModel, Pinned = pin };
		}

		// A model built during a mount change still has to go through normal frame retirement, even if nobody saw it.
		var currentMount = Content.MapMountVersion;
		if ( currentMount != mount )
		{
			RefreshModelMount( currentMount );
			return ModelPending( out pending );
		}

		return made;
	}

	RenderMesh ModelPending( out bool pending )
	{
		pending = true;
		pendingFrame = loadFrame;
		return null;
	}

	/// <summary>
	/// Seconds before a model whose file wasn't there is read again, unless the content changes first: doubled each time it
	/// still isn't, up to <see cref="MissingModelMostSeconds"/>, so one that never comes costs a read now and then.
	/// </summary>
	internal static double MissingModelSeconds { get; set; } = 1;

	/// <summary>The longest wait between reads of a model whose file still isn't there (<see cref="MissingModelSeconds"/>).</summary>
	internal static double MissingModelMostSeconds { get; set; } = 60;

	// Models whose files weren't there when read, by path: the content's version then, when to read again, and the wait after
	readonly Dictionary<string, ((int, long) Content, long RetryAt, double Wait)> missingModels = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Note a model read that found no file. Its read goes, so the next ask after the wait (or a content change) reads again:
	/// kept, it stayed missing until something reloaded it.
	/// </summary>
	void Missing( string path, ModelReadRequest read )
	{
		modelReads.TryRemove( KeyValuePair.Create( path, read ) );
		var wait = missingModels.TryGetValue( path, out var before ) ? Math.Min( before.Wait * 2, MissingModelMostSeconds ) : MissingModelSeconds;

		// A mount added after this request was queued is a change this miss hasn't seen.
		missingModels[path] = (read.ContentVersion, Stopwatch.GetTimestamp() + (long)(wait * Stopwatch.Frequency), wait);
	}

	/// <summary>Whether a model's file wasn't there when last read (<see cref="LoadModelAsync"/> said so without pending).</summary>
	internal bool ModelMissing( string path ) => missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.ContainsKey( path );

	/// <summary>
	/// Whether a model whose file wasn't there is to be read again now (the content changed, or its wait is over): what
	/// waits for it asks again. On the frame's thread, as <see cref="LoadModelAsync"/>.
	/// </summary>
	internal bool MissingModelDue( string path )
		=> missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.TryGetValue( path, out var missing ) && (missing.Content != Content.Version || Stopwatch.GetTimestamp() >= missing.RetryAt);

	/// <summary>
	/// A model's file changed (a reload): forget what was made of it and its read, so the next ask reads and makes it again.
	/// Every mesh group set of it goes. What was made of it before is freed once nothing holds it, as a model let go is
	/// (<see cref="ModelGraceSeconds"/>, kept while drawn), pinned or not: no ask returns it again.
	/// </summary>
	internal void InvalidateModel( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return;
		modelReads.TryRemove( path, out _ );
		unmadeReads.Remove( path );
		missingModels.Remove( path );
		Interlocked.Increment( ref modelReadChanges );

		invalidated.Clear();
		foreach ( var (key, _) in streamedModels )
		{
			if ( string.Equals( key.Path, path, StringComparison.OrdinalIgnoreCase ) ) invalidated.Add( key );
		}

		if ( invalidated.Count == 0 ) return;
		lock ( modelLives )
		{
			foreach ( var key in invalidated )
			{
				if ( streamedModels.Remove( key, out var mesh ) ) DetachStreamedModel( mesh );
			}
		}

		invalidated.Clear();
	}

	readonly List<(string Path, ulong Groups)> invalidated = new();

	int modelMountVersion;

	// On the render thread: a new mount changes path lookup, not the meshes an old world already holds.
	void RefreshModelMount( int mount )
	{
		if ( modelMountVersion == mount ) return;
		modelMountVersion = mount;
		if ( streamedModels.Count > 0 )
		{
			lock ( modelLives )
			{
				foreach ( var mesh in streamedModels.Values ) DetachStreamedModel( mesh );
				streamedModels.Clear();
			}
		}

		foreach ( var entry in modelReads )
		{
			// CPU callers can already have queued a newer read than this frame knows about.
			if ( entry.Value.MountVersion != mount && entry.Value.MountVersion != Content.MapMountVersion )
				modelReads.TryRemove( entry );
		}
		unmadeReads.Clear();
		Interlocked.Increment( ref modelReadChanges );
	}

	// Under modelLives' lock. Detaching must not let an old mesh's eventual free evict its replacement.
	void DetachStreamedModel( RenderMesh mesh )
	{
		if ( mesh is null || !modelLives.TryGetValue( mesh, out var life ) ) return;
		life.Key = default;
		life.Pinned = false;
		if ( life.Holders == 0 ) QueueUnheld( life );
	}

	//
	// Model lifetimes: a model loaded for worlds' mirrors is held by each (HoldModel) and freed a while after the last lets
	// go (ReleaseModel), its vertices and indices given back to the GPU-driven pages
	//

	sealed class ModelLife
	{
		public (string Path, ulong Groups) Key;

		public RenderMesh Mesh;

		/// <summary>Its geometry, whose last use (<see cref="BackendModel.LastUsedFrame"/>) says whether anything still draws it.</summary>
		public BackendModel Model;
		public int Holders;
		public bool Pinned;
		public long ReleasedAt;

		/// <summary>The device frame the last holder let it go in.</summary>
		public long ReleasedFrame;

		/// <summary>Whether it has been reported as drawn after its last holder let it go.</summary>
		public bool Reported;

		/// <summary>Whether it's in the unheld models, once however often it was held and let go again.</summary>
		public bool Queued;
	}

	readonly Dictionary<RenderMesh, ModelLife> modelLives = new( ReferenceEqualityComparer.Instance );
	readonly List<ModelLife> unheldModels = new();
	readonly List<RenderMesh> freeing = new();
	HashSet<string> freedPaths;
	List<string> warnings;

	/// <summary>Seconds a model nothing holds is kept, so the same map loaded again soon finds it.</summary>
	public static double ModelGraceSeconds { get; set; } = 10;

	/// <summary>Models freed after nothing held them, for soaks and tests.</summary>
	public int ModelsFreed { get; private set; }

	/// <summary>A world draws <paramref name="mesh"/> (loaded unpinned by <see cref="LoadModelAsync"/>).</summary>
	public void HoldModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives )
		{
			if ( modelLives.TryGetValue( mesh, out var life ) ) life.Holders++;
		}
	}

	/// <summary>A world that held <paramref name="mesh"/> no longer draws it: the last one lets it go after <see cref="ModelGraceSeconds"/>.</summary>
	public void ReleaseModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives )
		{
			if ( !modelLives.TryGetValue( mesh, out var life ) || life.Holders == 0 ) return;
			if ( --life.Holders > 0 || life.Pinned ) return;
			QueueUnheld( life );
		}
	}

	void QueueUnheld( ModelLife life )
	{
		life.ReleasedAt = Stopwatch.GetTimestamp();
		life.ReleasedFrame = (long)Gpu.FrameNumber;
		if ( life.Queued ) return;
		life.Queued = true;
		unheldModels.Add( life );
	}

	/// <summary>
	/// A model made at run time (<see cref="MakeModel"/>, no file behind it) is held by worlds as a loaded one is
	/// (<see cref="HoldModel"/>) and freed <see cref="ModelGraceSeconds"/> after the last lets go: a game's procedural model
	/// still referenced after its map was unloaded held a vertex page and a 56 MiB index page. Its maker makes it again if
	/// it's asked for after that (<see cref="BackendModel.Freed"/>).
	/// </summary>
	public void TrackModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives ) modelLives.TryAdd( mesh, new ModelLife { Mesh = mesh, Model = mesh.Geometry as BackendModel } );
	}

	void PinModel( RenderMesh mesh )
	{
		lock ( modelLives )
		{
			if ( modelLives.TryGetValue( mesh, out var life ) ) life.Pinned = true;
		}
	}

	/// <summary>Models kept because something drew them after their last holder let go, for soaks and tests.</summary>
	public int ModelsDrawnUnheld { get; private set; }

	/// <summary>
	/// At a frame's start: free the models nothing has held for <see cref="ModelGraceSeconds"/> (the next ask loads them
	/// again), and the GPU-driven pages all of whose meshes have gone. One something drew after its last holder let go is
	/// kept, for another grace period from then, and reported once: freeing it would leave that draw binding destroyed buffers.
	/// </summary>
	void FreeUnheldModels()
	{
		RefreshModelMount( Content.MapMountVersion );

		if ( unheldModels.Count > 0 )
		{
			var due = Stopwatch.GetTimestamp() - (long)(ModelGraceSeconds * Stopwatch.Frequency);
			lock ( modelLives )
			{
				for ( int i = unheldModels.Count - 1; i >= 0; i-- )
				{
					var life = unheldModels[i];
					if ( life.Holders > 0 || life.Pinned )
					{
						life.Queued = false;
						unheldModels.RemoveAt( i );
						continue;
					}

					if ( life.ReleasedAt > due ) continue;
					if ( life.Model is { } drawn && drawn.LastUsedFrame > life.ReleasedFrame )
					{
						life.ReleasedAt = Stopwatch.GetTimestamp();
						life.ReleasedFrame = (long)Gpu.FrameNumber;
						ModelsDrawnUnheld++;
						if ( !life.Reported ) (warnings ??= new()).Add( drawn.Name );
						life.Reported = true;
						continue;
					}

					life.Queued = false;
					unheldModels.RemoveAt( i );
					modelLives.Remove( life.Mesh );
					freeing.Add( life.Mesh );
					if ( life.Key.Path is not null )
					{
						streamedModels.Remove( life.Key );
						Interlocked.Increment( ref modelReadChanges );
						(freedPaths ??= new( StringComparer.OrdinalIgnoreCase )).Add( life.Key.Path );
					}
				}
			}

			// A freed model's file (its vertices and indices as read) goes too, unless another of its mesh group sets is still made
			if ( freedPaths is { Count: > 0 } )
			{
				foreach ( var key in streamedModels.Keys ) freedPaths.Remove( key.Path );
				foreach ( var path in freedPaths )
				{
					if ( modelReads.TryGetValue( path, out var read ) && read.MountVersion == modelMountVersion )
						modelReads.TryRemove( KeyValuePair.Create( path, read ) );
				}
				freedPaths.Clear();
			}

			if ( warnings is not null )
			{
				foreach ( var name in warnings ) Warn?.Invoke( $"Borealis.Gpu: {name} is still drawn after the last world holding it let it go; kept until nothing draws it" );
				warnings.Clear();
			}

			foreach ( var mesh in freeing )
			{
				(mesh.Geometry as BackendModel)?.Free();
				ModelsFreed++;
			}

			// What the models' textures shared memory blocks with is moved out of those left mostly empty
			if ( freeing.Count > 0 && streamer is { } textures ) textures.CompactSoon();
			freeing.Clear();
		}

		lock ( freedMaterials )
		{
			if ( Volatile.Read( ref releasedMaterials ) is { } releases )
			{
				while ( releases.TryDequeue( out var released ) ) freedMaterials.Add( released );
			}

			// Ones let go of that a draw kept from before drew again since: their records go again, so they're held only while
			// such draws last
			gpuDrivenTables?.TakeRemade( freedMaterials );
			if ( freedMaterials.Count > 0 )
			{
				// A surface's fallback is what the engine's draws take for it: its records go with it
				foreach ( var material in freedMaterials )
				{
					if ( material is SurfaceMaterial { Fallback: { } fallback } ) freedFallbacks.Add( fallback );
				}

				freedMaterials.UnionWith( freedFallbacks );
				freedFallbacks.Clear();

				// Records first, then the objects, which are retired until the frames still on the GPU are done with them
				gpuDrivenTables?.MarkLetGo( freedMaterials );
				gpuDrivenTables?.ForgetMaterials( freedMaterials );
				surfaces?.Records.Forget( freedMaterials );

				// Their material objects and sets go, in one pass over the material cache, which hold them and their textures
				// otherwise; one still drawn makes them again. A surface keeps its fallback: a draw kept from before draws with it
				materialCache?.Invalidate( freedMaterials );
				RetiredMaterials?.AddRange( freedMaterials );
				freedMaterials.Clear();
			}
		}

		gpuDrivenTables?.FreeEmptyPages();
		Borealis.Source2.ContentBuffers.TrimIdle();
		Scratch.TrimIdle();
	}

	/// <summary>
	/// Read a procedural model's compiled bytes on a worker. The same reader can restore geometry after upload
	/// and must not hold the model alive; it returns null once the model is gone.
	/// </summary>
	public Task<ModelFile> ReadModelAsync( Func<byte[]> save )
		=> ReadModelAsync<object>( read => save() is { } bytes ? ModelFile.Read( bytes, read, save ) : null, null, null );

	/// <summary>
	/// Read a procedural model on a worker. The material predicate checks captured draw state without accessing native
	/// objects or creating materials on the worker.
	/// </summary>
	internal Task<ModelFile> ReadModelAsync<T>( Func<Func<string, byte[]>, ModelFile> read, T state, Func<T, int, int, bool> hasRuntimeMaterial )
	{
		Interlocked.Increment( ref readsPending );
		QueueWorkItem();
		return Read( async () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return null;
				ModelFile file;
				using ( Zones.ModelRead.Start() ) file = read( Content.TryRead );
				return file is null ? null : await ReadModelAhead( file, state, hasRuntimeMaterial ).ConfigureAwait( false );
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		} ).Unwrap();
	}

	/// <summary>
	/// A model <see cref="ReadModelAsync"/> read, made as <see cref="LoadModelAsync"/> makes one: null with
	/// <paramref name="pending"/> set while it's read or once this frame's budget is spent; ask again later. Null without
	/// pending when it couldn't be read. Call on one thread at a time.
	/// </summary>
	public RenderMesh MakeModel( Task<ModelFile> read, ulong meshGroups, bool drawFastPath, out bool pending, bool generateLevels = true )
		=> MakeModel<object>( read, null, null, meshGroups, drawFastPath, generateLevels, out pending );

	internal RenderMesh MakeModel<T>( Task<ModelFile> read, T source, Func<T, int, int, GpuMaterial> runtimeMaterial,
		ulong meshGroups, bool drawFastPath, bool generateLevels, out bool pending )
	{
		pending = !read.IsCompleted;
		RenderMesh mesh = null;
		if ( !pending && read.IsCompletedSuccessfully && read.Result is { } file )
			pending = !TryMakeModel( read, file, meshGroups, drawFastPath, generateLevels, source, runtimeMaterial, out mesh );
		if ( pending ) pendingFrame = loadFrame;
		return mesh;
	}

	readonly Dictionary<(Task<ModelFile> Read, ulong Groups, bool FastPath, bool Levels), (BackendModel.Builder Builder, long Used)> modelBuilds = new();

	bool TryMakeModel<T>( Task<ModelFile> read, ModelFile file, ulong groups, bool drawFastPath, bool generateLevels,
		T source, Func<T, int, int, GpuMaterial> runtimeMaterial, out RenderMesh mesh )
	{
		mesh = null;
		var key = (read, groups, drawFastPath, generateLevels);
		modelBuilds.TryGetValue( key, out var candidate );
		var builder = candidate.Builder;
		if ( builder is not null ) modelBuilds[key] = (builder, Stopwatch.GetTimestamp());
		if ( !ModelDependenciesReady( file ) || !TimeForLoad() ) return false;

		if ( builder is null )
		{
			builder = new BackendModel.Builder( this, file, generateLevels );
			modelBuilds[key] = (builder, Stopwatch.GetTimestamp());
		}

		var started = Stopwatch.GetTimestamp();
		try
		{
			using var zone = Zones.ModelMake.Start();
			using var uploads = Gpu.DeferUploads();
			while ( !builder.Ready )
			{
				if ( !TimeForLoad() ) return false;
				var bytes = builder.NextUploadBytes( Uploads.Room( UploadUse.Models ) );
				if ( bytes < 0 || !AdmitModelUnit( bytes ) ) return false;
				var before = Gpu.DeferredUploadBytes;
				try { builder.Step( (int)bytes ); }
				finally { Uploads.Charge( UploadUse.Models, Math.Max( bytes, Gpu.DeferredUploadBytes - before ) ); }
			}

			if ( Stopwatch.GetTimestamp() > budgetEnd ) return false;
			mesh = builder.Complete( groups, drawFastPath, source, runtimeMaterial );
			modelBuilds.Remove( key );
			return true;
		}
		catch
		{
			modelBuilds.Remove( key );
			builder.Dispose();
			throw;
		}
		finally
		{
			SlowModelMake( file.Name, started );
		}
	}

	// A format's single block row or a fixed shared lookup that cannot fit its configured share may go alone.
	bool AdmitModelUnit( long bytes ) => Uploads.Admits( UploadUse.Models, 0, bytes );

	/// <summary>A model taking longer than this to make (on the thread that asked) is logged.</summary>
	internal const double SlowModelMakeMs = 50;

	/// <summary>
	/// Logs (<see cref="GpuDevice.Warn"/>) a model made since <paramref name="started"/> that took over <see cref="SlowModelMakeMs"/>,
	/// with where it was asked for: what a long frame's <c>Borealis Model Make</c> zone waited on (a shader's module, its
	/// materials) is in the stack.
	/// </summary>
	void SlowModelMake( string name, long started )
	{
		var ms = Stopwatch.GetElapsedTime( started ).TotalMilliseconds;
		if ( ms > SlowModelMakeMs ) Warn?.Invoke( $"Borealis.Gpu: making model {name} took {ms:F1} ms on {System.Threading.Thread.CurrentThread.Name ?? "a thread"}: at {new StackTrace( 2, false )}" );
	}

	/// <summary>
	/// Whether this frame's <see cref="LoadBudgetMs"/> and <see cref="LoadUploadBytes"/> have room left; they start with the
	/// first thing made in the frame.
	/// </summary>
	bool WithinBudget() => TimeForLoad() && Uploads.HasRoom( UploadUse.Models );

	bool TimeForLoad()
	{
		var now = Stopwatch.GetTimestamp();
		if ( budgetFrame != loadFrame )
		{
			budgetFrame = loadFrame;
			var scale = LoadScale();
			budgetEnd = now + (long)((loading ? LoadingBudgetMs : LoadBudgetMs * scale) * Stopwatch.Frequency / 1000);
			Uploads.SetShare( UploadUse.Models, loading ? LoadingUploadBytes : (long)(LoadUploadBytes * scale) );
		}

		return now <= budgetEnd;
	}

	// How much more than LoadBudgetMs (and LoadUploadBytes) the next frame may spend making models: the share of the last
	// frame's time, up to LoadBudgetMaxMs
	double LoadScale() => Math.Clamp( LoadBudgetShare * lastFrameTicks * 1000.0 / Stopwatch.Frequency / LoadBudgetMs, 1.0, Math.Max( LoadBudgetMaxMs / LoadBudgetMs, 1.0 ) );

	/// <summary>
	/// The upload budget every kind of content this device makes as it arrives shares (<see cref="UploadBudget"/>): models
	/// (within <see cref="LoadUploadBytes"/> a frame, <see cref="LoadingUploadBytes"/> behind a loading screen), meshlets, LODs
	/// and streamed textures.
	/// </summary>
	public UploadBudget Uploads { get; }


	readonly ConcurrentDictionary<string, Lazy<Task>> textureReads = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, Lazy<Task>> tailReads = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A texture as <see cref="LoadTexture"/> makes it, without waiting: read and decoded on a worker, then made within
	/// <see cref="LoadBudgetMs"/>; null with <paramref name="pending"/> set until then. Call on one thread at a time. With
	/// <paramref name="hold"/> the texture it returns is held by the caller until <see cref="ReleaseTexture"/> (as
	/// <see cref="HoldTexture"/> holds one), not pinned.
	/// </summary>
	public GpuTexture LoadTextureAsync( string path, out bool pending, bool hold = false )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		if ( PrepareTexture( path, tail: false ) )
			return LoadOnce( path, streamed: false, hold, readyOnly: true, out pending );

		pending = true;
		pendingFrame = loadFrame;
		return null;
	}

	bool PrepareTexture( string path, bool tail )
	{
		if ( string.IsNullOrEmpty( path ) ) return true;
		var read = RequestTexture( path, tail, demand: true );
		if ( !read.IsCompleted ) return false;
		read.GetAwaiter().GetResult();
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) ) return true;
			if ( !HasReadTexture( path, tail ) ) return false;
			var ahead = readTextures[path];
			ahead.ReadAt = Stopwatch.GetTimestamp();
			ahead.RequestedAt = ahead.ReadAt;
			if ( ahead.Uploaded || ahead.File is not { } file || file.Format == Format.Unknown || (file.TopMip > 0 && !TextureStreamer.Streams( file )) ) return true;
			return UploadAhead( path, ahead, file );
		}
	}

	// Write bands of one subresource at a time. Publish only after the last band has been recorded, so nothing samples
	// a partly loaded image and its first draw follows the deferred writes.
	bool UploadAhead( string path, AheadTexture ahead, TextureFile file )
	{
		if ( !TimeForLoad() ) return false;
		using var scope = Gpu.DeferUploads();
		if ( !ahead.Image.IsValid ) return false;

		if ( ahead.Mip < 0 ) ahead.Mip = file.TopMip;
		while ( ahead.Mip < file.Mips && TimeForLoad() )
		{
			var mip = ahead.Mip;
			var slice = ahead.Slice;
			var rows = file.MipRows( mip );
			var width = Math.Max( file.Width >> mip, 1 );
			var height = Math.Max( file.Height >> mip, 1 );
			var pitch = file.Format.RowPitch( width );
			var layerBytes = file.MipBytes( mip ) / file.Slices;
			var volume = file.Dimension == TextureDimension.Texture3D;
			var room = Math.Min( Uploads.Room( UploadUse.Models ), 1L << 20 );
			var count = (int)Math.Min( rows - ahead.Row, room / pitch );
			if ( count == 0 && !AdmitModelUnit( pitch ) ) return false;
			count = Math.Max( count, 1 );
			var bytes = count * pitch;
			var blockHeight = file.Format.IsCompressed() ? 4 : 1;
			var y = ahead.Row * blockHeight;
			var bandHeight = Math.Min( count * blockHeight, height - y );
			var from = ahead.Row == 0 && ahead.Z == 0 ? ImageLayout.Undefined : ImageLayout.ShaderRead;
			if ( ahead.Staged.IsValid || volume )
			{
				var list = Gpu.DeferredTextureTransfer( ahead.Image, ahead.Staged );
				var barrier = new TextureBarrier
				{
					OldLayout = from,
					NewLayout = ImageLayout.CopyDestination,
					SourceStage = PipelineStage.AllCommands,
					SourceAccess = MemoryAccess.MemoryWrite,
					DestinationStage = PipelineStage.Transfer,
					DestinationAccess = MemoryAccess.TransferWrite,
					BaseMip = mip - file.TopMip,
					MipCount = 1,
					BaseLayer = slice,
					LayerCount = 1,
				};
				list.Barrier( barrier );
				if ( volume )
				{
					var data = file.Mip( mip ).Slice( (ahead.Z * rows + ahead.Row) * pitch, bytes );
					list.UpdateVolumeBand( data, mip - file.TopMip, width, bandHeight, y, ahead.Z );
				}
				else
				{
					ahead.StagingOffset = (ahead.StagingOffset + 15) & ~15L;
					list.CopyFrom( ahead.Staged, ahead.StagingOffset + (long)ahead.Row * pitch, mip - file.TopMip, slice, width, bandHeight, 0, y );
				}
				list.Barrier( barrier with
				{
					OldLayout = ImageLayout.CopyDestination,
					NewLayout = ImageLayout.ShaderRead,
					SourceStage = PipelineStage.Transfer,
					SourceAccess = MemoryAccess.TransferWrite,
					DestinationStage = PipelineStage.AllCommands,
					DestinationAccess = MemoryAccess.MemoryRead,
				} );
			}
			else
			{
				var data = file.Mip( mip ).Slice( slice * layerBytes + ahead.Row * pitch, bytes );
				Gpu.WriteTextureRows( ahead.Image, data, mip - file.TopMip, slice, y, bandHeight, from );
			}

			Uploads.Charge( UploadUse.Models, bytes );
			ahead.Row += count;
			if ( ahead.Row < rows ) continue;
			ahead.Row = 0;
			if ( volume && ++ahead.Z < Math.Max( file.Depth >> mip, 1 ) ) continue;
			ahead.Z = 0;
			ahead.StagingOffset += layerBytes;
			if ( ++ahead.Slice < file.Slices ) continue;
			ahead.Slice = 0;
			ahead.Mip++;
		}

		if ( ahead.Mip != file.Mips ) return false;
		ahead.Uploaded = true;
		ReleaseAheadImageCredit( ahead );
		CountAhead( ahead, -1 );
		file.Release();
		if ( ahead.Staged.IsValid )
		{
			ReleaseStaging( ahead.Staged );
			ahead.Staged = default;
			StagedTextures++;
		}

		return true;
	}

	Task RequestTexture( string path, bool tail, bool demand = false )
	{
		if ( string.IsNullOrEmpty( path ) || workItems.IsClosed ) return Task.CompletedTask;
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) || makingTextures.Contains( path ) || HasReadTexture( path, tail ) ) return Task.CompletedTask;
			if ( demand ) textureReadDemand.TryAdd( path, 0 );
			if ( tail && textureReads.TryGetValue( path, out var whole ) ) return whole.Value;
		}

		var reads = tail ? tailReads : textureReads;
		return reads.GetOrAdd( path, static ( path, state ) => new Lazy<Task>( () => state.Device.StartTextureRead( path, state.Tail ) ), (Device: this, Tail: tail) ).Value;
	}

	// Under the texture cache lock: a whole read can serve either request, a tail read can serve only a streamed one.
	bool HasReadTexture( string path, bool tail )
		=> readTextures.TryGetValue( path, out var ahead ) && ahead.Version == Content.Version && (tail || ahead.Whole);

	async Task StartTextureRead( string path, bool tail )
	{
		Interlocked.Increment( ref readsPending );
		QueueWorkItem();
		await Read( async () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return false;
				await ReadTextureAhead( path, tail ).ConfigureAwait( false );
				return true;
			}
			finally
			{
				(tail ? tailReads : textureReads).TryRemove( path, out _ );
				if ( !tail || !textureReads.ContainsKey( path ) ) textureReadDemand.TryRemove( path, out _ );
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		} ).Unwrap().ConfigureAwait( false );
	}

	readonly ConcurrentDictionary<string, Lazy<Task>> materialReads = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A material as <see cref="ModelMaterial"/> holds it, without waiting: its file and textures read and decoded on a worker
	/// (as a model's materials are), then held and made; null with <paramref name="pending"/> set until they're read, and
	/// held only once it's returned. A world's sky asked for again after it was let go read its 64 MiB cube on the main
	/// thread (~300 ms in the next map's first frames).
	/// </summary>
	public GpuMaterial ModelMaterialAsync( string path, out bool pending )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return ModelMaterial( path );
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return ModelMaterial( path );
		}

		// Read, it's made within the frame's budget as a model is: with the models' share spent it waits for the next frame
		if ( !MaterialDependenciesReady( path ) || !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		// What its textures upload counts in the models' share of the frame, as a model's does
		var deferred = Gpu.DeferredUploadBytes;
		try
		{
			using ( Gpu.DeferUploads() )
				return ModelMaterial( path );
		}
		finally
		{
			Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		}
	}

	/// <summary>
	/// Whether the material at <paramref name="path"/> is made or its file and textures have been read (as
	/// <see cref="ModelMaterialAsync"/> reads them), so making it now reads nothing on the calling thread; if neither, starts
	/// the read. Holds nothing.
	/// </summary>
	public bool MaterialRead( string path )
	{
		if ( MaterialDependenciesReady( path ) ) return true;
		pendingFrame = loadFrame;
		return false;
	}

	/// <summary>Whether no read of a material's files started by <see cref="MaterialRead"/> is still going.</summary>
	public bool MaterialReadDone( string path ) => !materialReads.TryGetValue( path, out var read ) || read.IsValueCreated && read.Value.IsCompleted;

	bool MaterialDependenciesReady( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return true;
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return true;
		}

		if ( readMaterials.TryGetValue( path, out var read ) && read.Version == Content.Version && read.Revision == materialReadRevisions.GetValueOrDefault( path ) )
		{
			if ( read.File is null ) return true;
			var ready = true;
			foreach ( var (_, texture) in read.File.Textures )
			{
				ready &= PrepareTexture( texture, StreamTextures );
			}
			return ready;
		}

		var loading = RequestMaterial( path );
		if ( loading.IsCompleted ) loading.GetAwaiter().GetResult();
		return false;
	}

	bool ModelDependenciesReady( ModelFile file )
	{
		if ( !modelMaterialPaths.TryGetValue( file, out var paths ) ) return true;
		var ready = true;
		foreach ( var path in paths ) ready &= MaterialDependenciesReady( path );
		return ready;
	}

	Task RequestMaterial( string path )
	{
		if ( string.IsNullOrEmpty( path ) || workItems.IsClosed ) return Task.CompletedTask;
		if ( readMaterials.TryGetValue( path, out var existing ) && existing.Version == Content.Version && existing.Revision == materialReadRevisions.GetValueOrDefault( path ) ) return Task.CompletedTask;
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return Task.CompletedTask;
		}

		return materialReads.GetOrAdd( path, static ( path, device ) => new Lazy<Task>( () => device.StartMaterialRead( path ) ), this ).Value;
	}

	Task StartMaterialRead( string path )
	{
		Interlocked.Increment( ref readsPending );
		QueueWorkItem();
		return Read( () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return false;
				ReadMaterialAhead( path );
				return true;
			}
			finally
			{
				materialReads.TryRemove( path, out _ );
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		} );
	}

	/// <summary>Whether a texture has been read for <see cref="LoadTextureAsync"/> (or isn't being), so asking again can make it.</summary>
	public bool TextureRead( string path ) => !textureReads.TryGetValue( path, out var read ) || read.IsValueCreated && read.Value.IsCompleted;

	/// <summary>Whether a model's files have been read for <see cref="LoadModelAsync"/>, so asking again can make it.</summary>
	public bool ModelRead( string path ) => modelReads.TryGetValue( path, out var read ) && read.MountVersion == Content.MapMountVersion && read.IsValueCreated && read.Value.IsCompleted;

	/// <summary>
	/// Whether a model's files are being read for <see cref="LoadModelAsync"/> now. Once not (read, let go, or found missing),
	/// asking again makes it, reads it again, or says it isn't there.
	/// </summary>
	internal bool ModelReading( string path ) => !string.IsNullOrEmpty( path ) && modelReads.TryGetValue( path, out var read ) && read.MountVersion == Content.MapMountVersion && (!read.IsValueCreated || !read.Value.IsCompleted);

	/// <summary>A model's file as <see cref="LoadModelAsync"/> reads it, on a worker, shared with it: null where there's none.</summary>
	public Task<ModelFile> ReadModel( string path ) => RequestModelRead( path ).Value;

	sealed class ModelReadRequest( BackendDevice device, string path, int mount )
		: Lazy<Task<ModelFile>>( () => device.StartRead( path ) )
	{
		public readonly int MountVersion = mount;
		public readonly (int, long) ContentVersion = device.Content.Version;
	}

	ModelReadRequest RequestModelRead( string path )
	{
		while ( true )
		{
			// Read the entry first so a stale version sample can't replace a newer entry that won a concurrent lookup.
			modelReads.TryGetValue( path, out var current );
			var mount = Content.MapMountVersion;
			if ( current?.MountVersion == mount ) return current;

			var queued = new ModelReadRequest( this, path, mount );
			if ( current is null ? modelReads.TryAdd( path, queued ) : modelReads.TryUpdate( path, queued, current ) )
				return queued;
		}
	}

	Task<ModelFile> StartRead( string path )
	{
		Interlocked.Increment( ref readsPending );
		Interlocked.Increment( ref modelReadChanges );
		QueueWorkItem();
		return Read( async () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return null;
				ModelFile file;
				using ( Zones.ModelRead.Start() )
					file = ReadContent( path ) is { } data ? ModelFile.Read( data, Content.TryRead, () => ReadContent( path ) ) : null;
				return file is null ? null : await ReadModelAhead<object>( file, null, null ).ConfigureAwait( false );
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		} ).Unwrap();
	}

	readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModelFile, HashSet<string>> modelMaterialPaths = new();

	byte[] ReadContent( string path )
	{
		using var zone = Zones.ContentRead.Start();
		return Content.TryRead( path );
	}

	async Task<ModelFile> ReadModelAhead<T>( ModelFile file, T state, Func<T, int, int, bool> hasRuntimeMaterial )
	{
		var paths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		for ( int mesh = 0; mesh < file.Meshes.Count; mesh++ )
		{
			var draws = file.Meshes[mesh].DrawCalls;
			bool mayUseRuntimeMaterial = hasRuntimeMaterial is not null && file.DrawsAtLod( mesh, 0 );
			for ( int draw = 0; draw < draws.Count; draw++ )
			{
				var call = draws[draw];
				// Match BackendModel.Create: a live LOD 0 material replaces the file when the draw can't use the shadow fast path.
				if ( mayUseRuntimeMaterial && (call.Flags & MeshDrawFlags.ShadowFastPath) == 0 && hasRuntimeMaterial( state, mesh, draw ) ) continue;
				var path = file.MaterialFor( call.Material, 0 );
				if ( !string.IsNullOrEmpty( path ) ) paths.Add( path );
			}
		}
		modelMaterialPaths.Add( file, paths );
		await Task.WhenAll( paths.Select( RequestMaterial ) ).ConfigureAwait( false );

		return file;
	}

	void ReadMaterialAhead( string path )
	{
		var version = Content.Version;
		var revision = materialReadRevisions.GetValueOrDefault( path );

		MaterialFile file;
		bool found;
		using ( Zones.MaterialRead.Start() )
		{
			var data = ReadContent( path );
			found = data is not null;
			file = found ? ReadMaterial( data ) : null;
		}

		// Its shader too: the first load of one reads a large file, and a package's may recompile; and the render state its
		// stencil check reads (a pass module's preprocessed lines)
		if ( !string.IsNullOrEmpty( file?.Shader ) )
		{
			lock ( shaderReadGate )
			{
				if ( stoppingShaderReads || workItems.IsClosed ) return;
				shaderReaders++;
			}
			try
			{
				using var zone = Zones.ShaderRead.Start();
				BackendMaterial.ReadStencilAhead( Shaders, Shaders.Load( file.Shader ), file );
			}
			finally { EndShaderRead(); }
		}

		if ( file is not null )
			foreach ( var texture in file.Textures.Values ) _ = RequestTexture( texture, StreamTextures );

		if ( version == Content.Version && revision == materialReadRevisions.GetValueOrDefault( path ) )
			readMaterials[path] = (file, found, version, revision, Stopwatch.GetTimestamp());
	}

	readonly object shaderReadGate = new();
	int shaderReaders;
	bool stoppingShaderReads;

	// A timed-out content worker still owns its GPU lease. The last shader reader also owns the library
	// until it exits, rather than letting teardown clear it out from under an admitted read.
	void DisposeReadShaders()
	{
		lock ( shaderReadGate )
		{
			stoppingShaderReads = true;
			if ( shaderReaders != 0 ) return;
		}
		Shaders.Dispose();
	}

	void EndShaderRead()
	{
		lock ( shaderReadGate )
		{
			if ( --shaderReaders != 0 || !stoppingShaderReads ) return;
		}
		Shaders.Dispose();
	}

	async Task ReadTextureAhead( string path, bool tail )
	{
		// Nothing more once the device is going (Dispose waits for the read this is part of)
		if ( workItems.IsClosed || string.IsNullOrEmpty( path ) ) return;
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) || HasReadTexture( path, tail ) ) return;
		}

		var ahead = new AheadTexture { Whole = !tail, Version = Content.Version };
		long reserved = 0;
		try
		{
			var cpu = ReadAheadCost( path, tail, ahead );
			if ( cpu != 0 )
			{
				if ( !await ReserveReadAhead( path, cpu ).ConfigureAwait( false ) ) return;
				reserved = cpu;
				if ( !await Read( () => ReadAndPrepareTexture( path, tail, ahead, reserved ) ).Unwrap().ConfigureAwait( false ) ) return;
			}
			else ahead.Whole = true;

			lock ( loadedTextures )
			{
				PublishAhead( path, ref ahead );
				if ( ahead is null )
				{
					reservedReadAhead -= reserved;
					reserved = 0;
				}
			}
		}
		catch ( InvalidDataException e )
		{
			var failed = new AheadTexture { Version = ahead.Version, Whole = ahead.Whole, Error = e };
			PublishAhead( path, ref failed );
		}
		finally
		{
			try { ReleaseAhead( ahead ); }
			finally
			{
				if ( reserved != 0 )
					lock ( loadedTextures ) reservedReadAhead -= reserved;
			}
		}
	}

	long ReadAheadCost( string path, bool tail, AheadTexture ahead )
	{
		ReadTextureInput( path, tail, ahead, 0 );
		return ahead.ReadCharge;
	}

	bool ReadTextureInput( string path, bool tail, AheadTexture ahead, long reserved )
	{
		string file = null;
		var result = Content.TryReadOpened<(BackendDevice Device, bool Tail, AheadTexture Ahead, long Reserved), AheadTexture>( path,
			static ( source, state ) => state.Device.ReadTextureInput( source, state.Tail, state.Ahead, state.Reserved ),
			(this, tail, ahead, reserved), ref file, out var revision );
		return result is not null || revision.Length < 0;
	}

	AheadTexture ReadTextureInput( Source2.ContentFiles.OpenedSource source, bool tail, AheadTexture ahead, long reserved )
	{
		var data = source.ReadPrefix( 4096, TextureFile.MetadataNeeded, 0, null );
		try
		{
			if ( data.IsNull ) return ahead;
			var (info, top, prefix, charge) = TextureFile.AheadBytes( data.Span, tail, source.Revision.Length );
			ahead.Whole = top == 0;
			if ( info.Format != Format.Unknown && !Gpu.SupportsTexture( info ) )
				throw new InvalidDataException( $"The GPU does not support {info.Format} {info.Dimension} at {info.Width}x{info.Height}x{info.Depth}, {info.Layers} layers, {info.Mips} mips" );
			if ( prefix > source.Revision.Length ) return ahead;
			if ( reserved == 0 )
			{
				ahead.ReadCharge = charge;
				return ahead;
			}
			// Admission can wait. Recheck the same open file that will supply the payload before growing its buffer.
			if ( charge > reserved ) return null;

			var previous = data.Length;
			if ( prefix > data.Capacity )
			{
				var grown = Source2.ContentBuffers.Rent( (int)prefix );
				data.Span.CopyTo( grown.Span );
				Source2.ContentBuffers.Return( data );
				data = grown;
			}
			else if ( prefix > previous ) data = data.WithLength( (int)prefix );
			if ( !source.ReadAt( previous, data.Span[previous..] ) || source.Changed ) return null;

			var owned = data;
			data = default;
			ahead.File = TextureFile.ReadStreamedPrefix( owned, top, 0, source.Revision );
			ahead.File.Source = source.Revision.File;
			return ahead;
		}
		finally { Source2.ContentBuffers.Return( data ); }
	}

	async Task<bool> ReadAndPrepareTexture( string path, bool tail, AheadTexture ahead, long reserved )
	{
		using ( Zones.TextureRead.Start() )
		{
			if ( !ReadTextureInput( path, tail, ahead, reserved ) ) return false;
		}
		return ahead.File is not { } texture || await PrepareTextureRead( path, ahead, TextureStreamer.Bytes( texture, texture.TopMip ) ).ConfigureAwait( false );
	}

	async Task<bool> PrepareTextureRead( string path, AheadTexture ahead, long bytes, TextureInfo? replacement = null )
	{
		var file = ahead.File;
		if ( file.Format == Format.Unknown ) return true;
		var stage = StageAheadBytes > 0 && bytes >= Math.Max( StageAheadBytes, ImageAheadBytes ) && file.Dimension != TextureDimension.Texture3D
			? RoundStaging( file.StagedBytes ) : 0;
		var start = Stopwatch.GetTimestamp();
		while ( !workItems.IsClosed )
		{
			if ( Uploads.TryHold( stage, bytes ) )
			{
				try
				{
					if ( workItems.IsClosed ) return false;
					if ( replacement is { } info )
					{
						try { ahead.Image = Gpu.CreateTextureReplacement( info ); }
						catch ( GpuException ) { return false; }
					}
					else ahead.Image = CreateAhead( file, path );
					if ( !ahead.Image.IsValid ) return false;
					ahead.HoldingImage = true;
					if ( stage > 0 ) ahead.Staged = Stage( file, stage );
					if ( ahead.Staged.IsValid ) file.Release();
					else file.Decode();
					return true;
				}
				finally
				{
					Uploads.Hold( (ahead.Staged.IsValid ? Gpu.SizeOf( ahead.Staged ) : 0) - stage,
						(ahead.HoldingImage ? Gpu.MemorySizeOf( ahead.Image ) : 0) - bytes );
				}
			}
			if ( replacement.HasValue || textureReadDemand.ContainsKey( path ) )
			{
				lock ( loadedTextures )
				{
					var now = Stopwatch.GetTimestamp();
					foreach ( var (key, old) in readTextures )
					{
						if ( old.Mip >= 0 || !old.HoldingImage || (old.RequestedAt != 0 && Stopwatch.GetElapsedTime( old.RequestedAt, now ).TotalSeconds < 1) ) continue;
						readTextures.Remove( key );
						CountAhead( old, -1 );
						ReleaseAhead( old );
						break;
					}
				}
			}
			else if ( Stopwatch.GetElapsedTime( start ).TotalMilliseconds >= ReadAheadWaitMs ) return false;
			await Task.Delay( 10 ).ConfigureAwait( false );
		}
		return false;
	}

	static long RoundStaging( long bytes ) => (bytes + (4L << 20) - 1) & ~((4L << 20) - 1);
	readonly List<(BufferHandle Buffer, long Size, ulong LastUse)> idleStaging = new();
	long idleStagingBytes;

	BufferHandle RentStaging( long size )
	{
		lock ( idleStaging )
		{
			for ( int i = idleStaging.Count - 1; i >= 0; i-- )
			{
				var spare = idleStaging[i];
				if ( spare.Size != size || !Gpu.IsFrameComplete( spare.LastUse ) ) continue;
				idleStaging.RemoveAt( i );
				idleStagingBytes -= size;
				return spare.Buffer;
			}
		}
		return Gpu.CreateBuffer( new BufferInfo { Size = size, Usage = BufferUsage.CopySource, Memory = MemoryLocation.Upload, Name = "Staged texture" } );
	}

	void ReleaseStaging( BufferHandle buffer )
	{
		var size = Gpu.SizeOf( buffer );
		Uploads.Release( size, 0 );
		lock ( idleStaging )
		{
			if ( !workItems.IsClosed && size <= (64L << 20) - idleStagingBytes )
			{
				idleStaging.Add( (buffer, size, Gpu.FrameNumber) );
				idleStagingBytes += size;
				return;
			}
		}
		Gpu.Destroy( buffer );
	}

	void FreeStagingPool()
	{
		lock ( idleStaging )
		{
			foreach ( var spare in idleStaging ) Gpu.Destroy( spare.Buffer );
			idleStaging.Clear();
			idleStagingBytes = 0;
		}
	}

	void ReleaseAheadImageCredit( AheadTexture ahead )
	{
		if ( !ahead.HoldingImage ) return;
		ahead.HoldingImage = false;
		Uploads.Release( 0, Gpu.MemorySizeOf( ahead.Image ) );
	}

	void PublishAhead( string path, ref AheadTexture ahead )
	{
		lock ( loadedTextures )
		{
			if ( workItems.IsClosed || loadedTextures.ContainsKey( path ) || ahead.Version != Content.Version ) return;
			if ( readTextures.TryGetValue( path, out var old ) )
			{
				if ( old.Version == ahead.Version && (old.Whole || !ahead.Whole) ) return;
				CountAhead( old, -1 );
				ReleaseAhead( old );
			}

			ahead.ReadAt = Stopwatch.GetTimestamp();
			if ( textureReadDemand.ContainsKey( path ) ) ahead.RequestedAt = ahead.ReadAt;
			readTextures[path] = ahead;
			CountAhead( ahead, 1 );
			ahead = null;
		}
	}
	Borealis.Gpu.TextureHandle CreateAhead( TextureFile texture, string path )
	{
		try
		{
			return texture.CreateEmpty( Gpu, path );
		}
		catch ( Borealis.Gpu.GpuException )
		{
			return default;
		}
	}

	/// <summary>An upload buffer holding <paramref name="texture"/>'s mips (<see cref="StageAheadBytes"/>), or none when there's no memory for one.</summary>
	Borealis.Gpu.BufferHandle Stage( TextureFile texture, long capacity )
	{
		Borealis.Gpu.BufferHandle staged = default;
		try
		{
			staged = RentStaging( capacity );
			texture.Stage( Gpu, staged );
			return staged;
		}
		catch ( Exception e )
		{
			if ( staged.IsValid ) Gpu.Destroy( staged );
			if ( e is not Borealis.Gpu.GpuException ) throw;
			// Written where it's made instead
			return default;
		}
	}

	void ReleaseAhead( AheadTexture ahead )
	{
		if ( ahead is null ) return;
		if ( ahead.Image.IsValid )
		{
			ReleaseAheadImageCredit( ahead );
			Gpu.Destroy( ahead.Image );
		}

		if ( ahead.Staged.IsValid )
		{
			ReleaseStaging( ahead.Staged );
		}

		ahead.File?.Release();
	}
}
