namespace Borealis.Gpu;

/// <summary>
/// Rotating upload buffers for in-flight frames. Copies record before consumers on the frame context.
/// </summary>
internal sealed class UploadRing<T> : IDisposable where T : unmanaged
{
	GpuBuffer<T>[] buffers;
	(int Length, int Version)[] prefixes;
	readonly string name;
	readonly GpuBuffer.UsageFlags usage;
	int frame;
	bool prefixPending;

	/// <summary>
	/// Create a buffer ring with the requested usage.
	/// </summary>
	public UploadRing( string name, GpuBuffer.UsageFlags usage = GpuBuffer.UsageFlags.Structured )
	{
		this.name = name;
		this.usage = usage;
	}

	/// <summary>
	/// The buffer the last upload went into.
	/// </summary>
	public GpuBuffer<T> Current { get; private set; }

	/// <summary>
	/// Copy <paramref name="data"/> into the next buffer round, growing it to fit, and make it current.
	/// </summary>
	public GpuBuffer<T> Upload( GpuContext context, ReadOnlySpan<T> data, int minimumCapacity = 1 )
	{
		var buffer = Advance( Math.Max( data.Length, minimumCapacity ) );
		if ( data.Length > 0 ) context.UploadBuffer( buffer, data );
		if ( prefixes is not null ) prefixes[frame] = default;
		return buffer;
	}

	/// <summary>
	/// Upload the whole span on a new or stale buffer, otherwise only the part after the versioned prefix.
	/// </summary>
	public GpuBuffer<T> UploadWithPrefix( GpuContext context, ReadOnlySpan<T> data, int prefixLength, int prefixVersion, out bool uploaded, int minimumCapacity = 1 )
	{
		var buffer = Advance( Math.Max( data.Length, minimumCapacity ) );
		prefixes ??= new (int, int)[buffers.Length];
		var prefix = (prefixLength, prefixVersion);
		prefixPending = true;
		var start = prefixes[frame] == prefix ? prefixLength : 0;
		uploaded = start < data.Length;
		if ( uploaded ) context.UploadBuffer( buffer, data[start..], start * System.Runtime.CompilerServices.Unsafe.SizeOf<T>() );
		prefixes[frame] = prefix;
		return buffer;
	}

	/// <summary>Discard prefix validity if its recorded upload never reached the GPU.</summary>
	internal void EndUpload( bool submitted )
	{
		if ( prefixPending && !submitted ) prefixes[frame] = default;
		prefixPending = false;
	}

	/// <summary>Rotate to the next buffer without recording a transfer, for callers that need extra synchronization.</summary>
	internal GpuBuffer<T> Advance( int needed )
	{
		buffers ??= new GpuBuffer<T>[RenderHost.Current.Device.FrameSlots];
		frame = (frame + 1) % buffers.Length;

		ref var buffer = ref buffers[frame];
		if ( buffer is null || buffer.ElementCount < needed )
		{
			buffer?.Dispose();
			buffer = new GpuBuffer<T>( Math.Max( needed, (buffer?.ElementCount ?? 0) * 2 ), usage, name );
			if ( prefixes is not null ) prefixes[frame] = default;
		}

		Current = buffer;
		return buffer;
	}

	public void Dispose()
	{
		if ( buffers is null ) return;
		for ( int i = 0; i < buffers.Length; i++ )
		{
			buffers[i]?.Dispose();
			buffers[i] = null;
		}

		prefixes = null;
		prefixPending = false;
		Current = null;
	}
}
