using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// Giving a texture another image under the same handle (<see cref="Replace"/>): a streamed texture's image of other mips,
/// a copy in other memory. The handle, its bindless slots, the persistent sets that bind it and the views made of it stay,
/// so nothing that holds the slot or the handle is made again; only the Vulkan image, memory and views change.
/// Pending work keeps its captured descriptor versions. A new recording sees the published image and views.
/// </summary>
public sealed unsafe partial class Device
{
	/// <summary>Frames a replacement waits for others to join it, so one descriptor publication swaps many images.</summary>
	public int ReplaceAfterFrames { get; set; } = 16;

	/// <summary>
	/// Seconds a replacement waits for others to join it as well as <see cref="ReplaceAfterFrames"/>, or 0 for none.
	/// </summary>
	public double ReplaceAfterSeconds { get; set; }

	/// <summary>Bytes of new images waiting that make them due at once, as video memory holds the old and the new until then.</summary>
	public long ReplaceAfterBytes { get; set; } = 128L << 20;

	/// <summary>Textures given new images so far, and waits for the GPU they took.</summary>
	public long TexturesReplaced { get; private set; }

	/// <summary>Replacement batches that had to wait for descriptor capacity instead of publishing a separate version.</summary>
	public long ReplacementWaits { get; private set; }

	// New images by the texture they're for, until BeginFrame swaps them in
	readonly Dictionary<TextureHandle, TextureHandle> replacements = new();
	readonly List<(TextureHandle Live, TextureHandle Image)> replacing = new();

	// What decides whether a waiting replacement may be published, and the candidates whose views would not fit.
	readonly Dictionary<TextureHandle, Func<bool>> replacementChecks = new();
	readonly List<(TextureHandle Live, TextureHandle Image)> rejectedReplacements = new();
	ulong replaceSince;
	long replaceSinceTicks;
	long replaceBytes, replacedBytes;
	bool replaceNow;

	/// <summary>
	/// Bytes of new images waiting to be swapped in (<see cref="Replace"/>): made and written, but nothing samples them yet,
	/// while the images they replace still take their memory.
	/// </summary>
	public long ReplacingBytes
	{
		get
		{
			lock ( replacements ) return replaceBytes;
		}
	}

	/// <summary>
	/// Bytes of the images waiting replacements will replace: in use until the swap, then destroyed with the frame
	/// (<see cref="RetiringBytes"/> until the GPU is done with them).
	/// </summary>
	public long ReplacedBytes
	{
		get
		{
			lock ( replacements ) return replacedBytes;
		}
	}

	/// <summary>Whether <paramref name="texture"/> is waiting for a new image (<see cref="Replace"/>).</summary>
	public bool IsReplacing( TextureHandle texture )
	{
		lock ( replacements ) return replacements.ContainsKey( texture );
	}

	/// <summary>
	/// Give <paramref name="texture"/> the image <paramref name="image"/> holds in a coming <see cref="BeginFrame"/>.
	/// Until publication, sampling uses the old image, which then retires with the last frame that could read it.
	/// <paramref name="image"/> is the caller's no more: its handle is
	/// destroyed with the old image, and must be completely written (submitted) by then. Same format, dimension, layers,
	/// samples and usage, but any size and mips: views of <paramref name="texture"/> made with <see cref="CreateView"/> are
	/// made again over the new image, so they must fit it. A second image for the same texture before the swap replaces the
	/// first.
	/// </summary>
	public void Replace( TextureHandle texture, TextureHandle image ) => ReplaceWhile( texture, image, null );

	/// <summary>
	/// <see cref="Replace"/>, swapped in only while <paramref name="publish"/> (asked on the thread that begins frames, under
	/// the replacements' lock, when the swap is due) says so: until then, or until <see cref="Withdraw"/>, it waits.
	/// </summary>
	public void ReplaceWhile( TextureHandle texture, TextureHandle image, Func<bool> publish )
	{
		var gated = EnterGate();
		try { lock ( textureViews ) QueueReplacement( texture, image, publish ); }
		finally { if ( gated ) ExitGate(); }
	}

	void QueueReplacement( TextureHandle texture, TextureHandle image, Func<bool> publish )
	{
		ref var live = ref Get( texture );
		ref var next = ref Get( image );
		if ( texture == image || live.External || next.External || live.Pinned || next.Pinned ) throw new ArgumentException( "Neither texture can be a swap chain image or the device's own" );
		if ( live.Info.Format != next.Info.Format || live.Info.Dimension != next.Info.Dimension || live.Info.Layers != next.Info.Layers || live.Info.Samples != next.Info.Samples || live.Info.Usage != next.Info.Usage )
		{
			throw new ArgumentException( $"{next.Info.Name} can't take {live.Info.Name}'s place: its format, dimension, layers, samples or usage differ" );
		}

		var bytes = VideoBytes( next.Memory );
		var leaving = VideoBytes( live.Memory );
		TextureHandle superseded;
		var had = false;
		lock ( replacements )
		{
			had = replacements.Remove( texture, out superseded );
			if ( had ) replaceBytes -= VideoBytes( Get( superseded ).Memory );
			else
			{
				if ( replacements.Count == 0 ) (replaceSince, replaceSinceTicks) = (FrameNumber, System.Diagnostics.Stopwatch.GetTimestamp());
				replacedBytes += leaving;
			}

			replacements[texture] = image;
			replaceBytes += bytes;
			if ( publish is not null ) replacementChecks[texture] = publish;
			else replacementChecks.Remove( texture );
		}

		if ( had ) Destroy( superseded );
	}

	// A texture destroyed with a replacement waiting (its memory, live): the replacement's forgotten, and its image, which
	// the caller destroys, returned
	TextureHandle CancelReplacement( TextureHandle texture, in Memory.Allocation live )
	{
		lock ( replacements )
		{
			if ( replacements.Count == 0 || !replacements.Remove( texture, out var image ) ) return default;
			replacementChecks.Remove( texture );
			replaceBytes -= VideoBytes( Get( image ).Memory );
			replacedBytes -= VideoBytes( live );
			return image;
		}
	}

	/// <summary>
	/// Take back a replacement still waiting for <paramref name="texture"/> (<see cref="Replace"/>):
	/// it keeps its image, and the new one is destroyed. False when there's none, as it's been swapped in.
	/// </summary>
	public bool Withdraw( TextureHandle texture )
	{
		var gated = EnterGate();
		try { lock ( textureViews ) return WithdrawReplacement( texture ); }
		finally { if ( gated ) ExitGate(); }
	}

	bool WithdrawReplacement( TextureHandle texture )
	{
		TextureHandle image;
		lock ( replacements )
		{
			if ( replacements.Count == 0 || !replacements.Remove( texture, out image ) ) return false;
			replacementChecks.Remove( texture );
			replaceBytes -= VideoBytes( Get( image ).Memory );
			replacedBytes -= VideoBytes( Get( texture ).Memory );
		}

		Destroy( image );
		return true;
	}

	// Whether a waiting replacement is held back by its check (ReplaceWhile's publish)
	bool Withheld( TextureHandle texture ) => replacementChecks.Count > 0 && replacementChecks.TryGetValue( texture, out var publish ) && !publish();

	/// <summary>Have every waiting replacement swapped in by the next <see cref="BeginFrame"/>: video memory ran short.</summary>
	public void ReplaceSoon()
	{
		lock ( replacements ) replaceNow = replacements.Count > 0;
	}

	/// <summary>Whether replacements waiting <paramref name="frames"/> frames and <paramref name="seconds"/> seconds are due by both limits.</summary>
	internal static bool ReplacementsDue( ulong frames, double seconds, int afterFrames, double afterSeconds ) => frames >= (ulong)Math.Max( afterFrames, 0 ) && seconds >= afterSeconds;

	/// <summary>
	/// In <see cref="BeginFrame"/>, prepare every new view and descriptor before swapping any image.
	/// Put off to the next frame while anything records.
	/// </summary>
	void ApplyReplacements()
	{
		lock ( replacements )
		{
			if ( replacements.Count == 0 ) return;
			if ( !replaceNow && replaceBytes < ReplaceAfterBytes && !ReplacementsDue( FrameNumber - replaceSince, System.Diagnostics.Stopwatch.GetElapsedTime( replaceSinceTicks ).TotalSeconds, ReplaceAfterFrames, ReplaceAfterSeconds ) ) return;

			if ( IsLost ) return;
		}

		if ( !TryBeginMove() ) return;
		List<DeviceMessage> diagnostics = null;
		try
		{
			lock ( replacements )
			{
				foreach ( var (live, image) in replacements )
				{
					if ( Withheld( live ) ) continue;
					if ( !ReplacementViewsFit( live, Get( image ) ) )
					{
						rejectedReplacements.Add( (live, image) );
						continue;
					}
					takingImageOf.Add( live, image );
					movedTextures.Add( live );
					replacing.Add( (live, image) );
				}

				foreach ( var (live, image) in rejectedReplacements )
				{
					RemoveReplacement( live, image );
					Destroy( image );
					if ( message is not null )
						(diagnostics ??= new()).Add( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.TextureReplacement", $"Rejected replacement for '{Get( live ).Info.Name}': an existing view cannot be made over the new image." ) );
				}
				if ( replacing.Count == 0 ) return;

				MakeViewsAhead();
				replacementViews.EnsureCapacity( viewsAhead.Count );
				foreach ( var (index, generation, view) in viewsAhead )
				{
					var handle = new TextureViewHandle( index, generation );
					replacementViews.Add( handle, view );
					movedViews.Add( handle );
				}

				if ( !TryPrepareBindlessPublication( QueueWaitReason.Replacement, out var waited, out var graphics, out var compute ) ) return;
				if ( waited ) ReplacementWaits++;
				var rewritten = PrepareDescriptorVersions( new TexturesIn( movedTextures, movedViews ) );

				foreach ( var (live, image) in replacing ) SwapImages( live, image );
				PutViewsIn();
				PublishDescriptorVersions();
				PublishQueueResourceWrites( graphics );
				PublishQueueResourceWrites( compute );
				RelocatedBindings += rewritten;
				TexturesReplaced += replacing.Count;
				Breadcrumb( "replacement images swap in, textures:", replacing.Count );

				// The donor handles hold the old images now, but the queue totals describe the resources as queued.
				foreach ( var (live, image) in replacing ) RemoveReplacement( live, image, swapped: true );
			}

			// Old descriptor versions, then views, then their images retire in dependency order.
			foreach ( var view in oldViews ) DestroyViewLater( view );
			foreach ( var (_, image) in replacing ) Destroy( image );
		}
		finally
		{
			CancelDescriptorVersions();
			DestroyViewsAhead();
			takingImageOf.Clear();
			replacing.Clear();
			rejectedReplacements.Clear();
			replacementViews.Clear();
			movedTextures.Clear();
			movedViews.Clear();
			oldViews.Clear();
			EndMove();
			if ( diagnostics is not null )
			{
				foreach ( var diagnostic in diagnostics )
				{
					try { message?.Invoke( diagnostic ); }
					catch ( Exception e ) { System.Diagnostics.Debug.WriteLine( e ); }
				}
			}
		}
	}

	bool ReplacementViewsFit( TextureHandle live, in TextureRecord image )
	{
		lock ( textureViews )
		{
			if ( !textureViews.TryGetValue( live, out var children ) ) return true;
			foreach ( var child in children )
			{
				ref var view = ref Get( child );
				if ( !ViewFits( image, view.Info ) ) return false;
				if ( (view.Roles & TextureUsage.Storage) != 0 && view.Info.MipCount == 0 && image.Info.Mips - view.Info.BaseMip != 1 ) return false;
			}
			return true;
		}
	}

	void RemoveReplacement( TextureHandle live, TextureHandle image, bool swapped = false )
	{
		replaceBytes -= VideoBytes( Get( swapped ? live : image ).Memory );
		replacedBytes -= VideoBytes( Get( swapped ? image : live ).Memory );
		replacements.Remove( live );
		replacementChecks.Remove( live );
		if ( replacements.Count == 0 ) replaceNow = false;
	}

	/// <summary>
	/// Exchange the images, memory, views and layouts of two textures, and point <paramref name="live"/>'s bindless slots at
	/// the new views. The other keeps its own slots (they go with it), which hold the views it had before.
	/// </summary>
	void SwapImages( TextureHandle live, TextureHandle image )
	{
		ref var kept = ref Get( live );
		ref var other = ref Get( image );
		(kept.Image, other.Image) = (other.Image, kept.Image);
		(kept.Memory, other.Memory) = (other.Memory, kept.Memory);
		(kept.Info, other.Info) = (other.Info, kept.Info);
		(kept.View, other.View) = (other.View, kept.View);
		(kept.SrgbView, other.SrgbView) = (other.SrgbView, kept.SrgbView);
		(kept.StorageView, other.StorageView) = (other.StorageView, kept.StorageView);
		(kept.Attachments, other.Attachments) = (other.Attachments, kept.Attachments);
		(kept.Layouts, other.Layouts) = (other.Layouts, kept.Layouts);
		Allocator.SetOwner( kept.Memory, OwnerOf( live ) );
		Allocator.SetOwner( other.Memory, OwnerOf( image ) );

		if ( kept.BindlessIndex >= 0 ) Bindless.SetTexture( kept.BindlessIndex, kept.View, kept.SrgbView );
		if ( kept.StorageIndex >= 0 ) Bindless.SetStorage( kept.StorageIndex, kept.StorageView );
	}
}
