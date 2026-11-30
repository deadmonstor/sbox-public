using Borealis.Gpu;
using Borealis.Source2.Materials;
using Borealis.Source2.Shaders;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// A Borealis texture that's a <see cref="Borealis.Gpu"/> texture. It remembers the layout its last recorded use left it
/// in, so Borealis's barriers, which name only where a texture is going, become full transitions.
/// </summary>
internal sealed class BackendTexture : GpuTexture
{
	internal BackendDevice Device { get; }
	readonly TextureDesc desc;
	readonly int bindlessIndex;
	volatile bool disposed;

	/// <summary>
	/// Times a recorded scope or region cleared it as a depth target: a Hi-Z built from it before a clear no longer bounds
	/// what it holds (<see cref="BackendDevice.VisibilityView.HiZBuiltClears"/>).
	/// </summary>
	internal int DepthClears;

	public BackendTexture( BackendDevice device, TextureHandle handle, in TextureDesc desc, string name )
	{
		Device = device;
		bindlessIndex = Math.Max( device.Gpu.BindlessIndex( handle ), 0 );
		this.desc = desc;
		Handle = handle;
		Name = name;
		Dimension = desc.Cube ? TextureDimension.TextureCube : desc.Depth > 1 ? TextureDimension.Texture3D : TextureDimension.Texture2D;
	}

	/// <summary>Its image's handle, which stays while the image is replaced for one of other mips as it streams (<see cref="Stream"/>, <see cref="Swap"/>).</summary>
	public TextureHandle Handle { get; }

	public string Name { get; }

	/// <summary>Its streaming state while only some of its mips may be resident, or null when it holds them all.</summary>
	public StreamedTexture Stream { get; set; }

	/// <summary>
	/// Take a new image (a streamed texture's other mips, or a copy in other memory) under the same handle: the handle, its
	/// bindless index and what binds it stay, so nothing that names this texture is made again. Its draws sample the new image
	/// once <see cref="Device.Replace"/> swaps it in, and the old one is destroyed once the GPU is done with it. Between frames only.
	/// </summary>
	/// <remarks>With <paramref name="publish"/>, swapped in only while it says so when the swap is due (<see cref="Device.ReplaceWhile"/>).</remarks>
	public void Swap( TextureHandle image, Func<bool> publish = null )
	{
		lock ( viewGate )
		{
			if ( disposed )
			{
				Device.Gpu.Destroy( image );
				return;
			}

			BackendContext.ForgetMipViews( this, Device.Gpu );
			Device.Gpu.ReplaceWhile( Handle, image, publish );
			Layout = ImageLayout.ShaderRead;
			FrameBufferMipShader = null;
		}
	}

	/// <summary>The layout the last recorded use left it in.</summary>
	public ImageLayout Layout { get; set; }

	/// <summary>
	/// Set for a view of an image something else owns (an engine texture's, <c>BorealisViewOf</c>): disposing the view ends
	/// this instead of destroying the image, whose owner is the one thing that destroys it. The views made over the image for
	/// this texture (its array view, compute's mip views) are the lease's, which retires them with it.
	/// </summary>
	internal ITextureLease Lease { get; init; }

	// Assigned by the file cache before publication; non-file textures never acquire a path hold.
	internal string ContentPath { get; set; }

	/// <summary>Set when the device lets go of it by path (<see cref="BackendDevice.ReleaseTextures"/>), before it's disposed: no new hold is taken on it.</summary>
	internal volatile bool Freeing;

	/// <summary>The tiled shader that last made a complete frame copy mip chain; null if it must be rebuilt.</summary>
	internal ShaderFile FrameBufferMipShader { get; set; }

	/// <summary>Its shape, which a shader binding it must expect.</summary>
	public TextureDimension Dimension { get; init; }

	public override int Width => desc.Width;
	public override int Height => desc.Height;
	public override int Mips => Math.Max( desc.Mips, 1 );
	public override TextureFormat Format => desc.Format;
	public override int Samples => Math.Max( desc.Samples, 1 );
	public override bool IsCube => Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray;
	public override bool IsArray => !disposed && Dimension is TextureDimension.TextureCubeArray or TextureDimension.Texture2DArray;
	public override bool IsValid => !disposed;
	public override int BindlessIndex => disposed ? Device.MissingTextureViewIndex( false ) : bindlessIndex;
	public override Vector4 SheetData => default;

	public override int ViewIndex( bool srgb, TextureViewDimension dimension )
	{
		// A plain 2D texture read as an array (a baked lightmap) needs a view of that shape: a descriptor of another shape in
		// its slot is an invalid read
		if ( dimension == TextureViewDimension.Texture2DArray && Dimension == TextureDimension.Texture2D && Samples == 1 ) return ArrayViewIndex( srgb );
		return BindlessIndex + (srgb ? 1 : 0);
	}

	// A one-layer 2D array view of its image, made the first time it's asked for and made again over a new image by the device
	// (Device.Replace, relocation), so its slot stays
	TextureViewHandle arrayView, srgbArrayView;
	readonly Lock viewGate = new();

	int ArrayViewIndex( bool srgb )
	{
		lock ( viewGate )
		{
			if ( disposed ) return Device.MissingTextureViewIndex( srgb );
			var gpu = Device.Gpu;
			var format = gpu.InfoOf( Handle ).Format;
			srgb &= format.HasSrgb();
			ref var view = ref (srgb ? ref srgbArrayView : ref arrayView);
			if ( !view.IsValid )
			{
				var made = gpu.CreateBindlessView( Handle, new TextureViewInfo
				{
					Dimension = TextureDimension.Texture2DArray,
					LayerCount = 1,
					Format = srgb ? format.Srgb() : Borealis.Gpu.Format.Unknown,
				}, storage: false );
				try
				{
					Lease?.Adopt( made );
					view = made;
				}
				catch
				{
					gpu.Destroy( made );
					throw;
				}
			}

			return Math.Max( gpu.BindlessIndex( view ), 0 );
		}
	}

	public override void KeepResident() { }

	public override void Dispose() => DisposeCore( null );

	internal override void DisposeAfterRetirement( Action retired ) => DisposeCore( retired );

	void DisposeCore( Action retired )
	{
		lock ( viewGate )
		{
			if ( disposed ) return;
			disposed = true;
		}
		Interlocked.Increment( ref Device.TexturesDisposed );

		// A leased view's own views are the lease's, retired with it
		if ( Lease is { } lease )
		{
			BackendContext.DropMipViews( this );
			arrayView = srgbArrayView = default;
			lease.Dispose();
			retired?.Invoke();
			return;
		}

		BackendContext.ForgetMipViews( this, Device.Gpu );
		if ( arrayView.IsValid ) Device.Gpu.Destroy( arrayView );
		if ( srgbArrayView.IsValid ) Device.Gpu.Destroy( srgbArrayView );
		Device.Gpu.Destroy( Handle, retired );
	}

	public override string ToString() => Name;
}

/// <summary>
/// A texture's lease on an image something else owns (<see cref="BackendTexture.Lease"/>): ended once, when the texture is
/// disposed or collected. The views made over the image for the texture are given to it as they're made
/// (<see cref="Adopt"/>), so they go with the lease, never left behind by a texture collected undisposed.
/// </summary>
internal interface ITextureLease : IDisposable
{
	/// <summary>A view made over the image for the leased texture, destroyed when the lease ends.</summary>
	void Adopt( TextureViewHandle view );
}

/// <summary>
/// A <see cref="GpuBuffer"/>'s device side: a <see cref="Borealis.Gpu"/> buffer in video memory. A borrowed one
/// (<paramref name="owned"/> false) is someone else's buffer, which disposing leaves alone.
/// </summary>
internal sealed class BackendBuffer( BackendDevice device, BufferHandle handle, long size, string name, bool owned = true ) : IDisposable
{
	public BufferHandle Handle { get; } = handle;
	public BackendDevice Device { get; } = device;
	public long Size { get; } = size;
	public string Name { get; } = name;
	bool disposed;

	/// <summary>
	/// Whether it can still be bound: not disposed, and for a borrowed one, its owner hasn't destroyed it (an engine buffer a
	/// game disposed while an object's attributes still name it). Draws bind the default buffer otherwise.
	/// </summary>
	public bool Live => !disposed && Device.Gpu.IsAlive( Handle );

	public void Dispose()
	{
		if ( disposed || !owned ) return;
		disposed = true;
		Device.Gpu.Destroy( Handle );
	}

	public override string ToString() => Name;
}

/// <summary>
/// Shader parameters as a dictionary of what was set, falling back to a parent's: a segment's to its frame's. Constant
/// structs are kept as bytes. <see cref="Version"/> changes whenever anything here or above changes, so contexts know when
/// to rebind.
/// </summary>
internal sealed class BackendParameters : ShaderParameters
{
	// Writers and first reads of changed scalars take the gate. Readers of published snapshots don't.
	readonly object gate = new();
	readonly AttributeMap values;
	readonly AttributeMap combos;
	static long mergeOrders;
	readonly long mergeOrder = Interlocked.Increment( ref mergeOrders );

	// Every parameter set's Version is a stamp from this one counter, so no two states, of one set or of two, share one
	static int stamps;

	static int NextStamp()
	{
		int stamp;
		do stamp = Interlocked.Increment( ref stamps ); while ( stamp == 0 );
		return stamp;
	}

	// Its Version in the low half, and in the high half the parent's Version it was taken at. Read without a lock
	long state = (uint)NextStamp();

	/// <summary>Something here changed: a new stamp, keeping the parent's Version it's up to date with.</summary>
	void Changed( bool lightingOnly = false )
	{
		long seen, next;
		do
		{
			seen = Volatile.Read( ref state );
			next = (seen & ~0xFFFFFFFFL) | (uint)NextStamp();
		}
		while ( Interlocked.CompareExchange( ref state, next, seen ) != seen );
		if ( !lightingOnly ) Volatile.Write( ref lightingVersion, (int)next );
		RefreshResidentBindings();
	}

	public BackendParameters()
	{
		values = new AttributeMap( gate );
		combos = new AttributeMap( gate );
	}

	public BackendParameters Parent
	{
		get => Volatile.Read( ref field );
		set
		{
			if ( ReferenceEquals( Parent, value ) ) return;
			Volatile.Write( ref field, value );
			if ( Volatile.Read( ref residentObserved ) )
			{
				lock ( gate ) RefreshResidentBindings();
			}
		}
	}

	bool residentObserved, residentHasBindings;
	bool HasResidentBindings => pooled || Parent is not null || values.Count != 0 || combos.Count != 0;

	internal override bool WatchResidentBindings()
	{
		lock ( gate )
		{
			Volatile.Write( ref residentObserved, true );
			return residentHasBindings = HasResidentBindings;
		}
	}

	void RefreshResidentBindings()
	{
		if ( !residentObserved || residentHasBindings == HasResidentBindings ) return;
		residentHasBindings = !residentHasBindings;
		ResidentBindingsChanged();
	}

	/// <summary>
	/// Changes when this or a parent changes, or it takes another parent: a stamp from a counter every parameter set shares,
	/// taken again when its parent's moved on, so a value is never one it or another set had in another state (a sum of the
	/// two counts was: one edit here and another above could add up to the same).
	/// </summary>
	public int Version
	{
		get
		{
			var parent = Parent?.Version ?? 0;
			while ( true )
			{
				var seen = Volatile.Read( ref state );
				if ( (int)(seen >> 32) == parent ) return (int)seen;
				var next = ((long)parent << 32) | (uint)NextStamp();
				if ( Interlocked.CompareExchange( ref state, next, seen ) == seen ) return (int)next;
			}
		}
	}

	public object Get( StringToken name )
	{
		for ( var p = this; p is not null; p = p.Parent )
		{
			if ( p.values.TryGet( name.Value, out var value ) ) return ResolveTexture( Snapshot( value, p.gate ) );
		}

		return null;
	}

	public int? GetCombo( StringToken name )
	{
		for ( var p = this; p is not null; p = p.Parent )
		{
			if ( p.combos.TryGet( name.Value, out var value ) ) return (int)value;
		}

		return null;
	}

	void Store( StringToken name, object value )
	{
		lock ( gate )
		{
			// The same texture or buffer again changes nothing
			if ( value is not byte[] && values.TryGet( name.Value, out var old ) && ReferenceEquals( old, value ) ) return;
			Replace( name.Value, value );
			Changed( IsLighting( name.Value ) );
		}
	}

	// A number or vector: the same value again (one set every frame) changes nothing, boxes nothing, and leaves what readers
	// made of these parameters (layers, keys, plans) as it is
	void Store<T>( StringToken name, T value ) where T : struct
	{
		lock ( gate )
		{
			if ( SetScalar( name.Value, value ) ) Changed( IsLighting( name.Value ) );
		}
	}

	// Hold gate. Shared sets keep the typed value in a reusable slot; only a reader needs an immutable box.
	bool SetScalar<T>( uint name, T value ) where T : struct
	{
		values.TryGet( name, out var old );
		var scalar = old as SharedScalar<T>;
		if ( scalar is not null ? EqualityComparer<T>.Default.Equals( scalar.Value, value )
			: old is T same && EqualityComparer<T>.Default.Equals( same, value ) ) return false;

		if ( SharedBox( value ) is { } shared ) Replace( name, shared );
		else if ( !pooled )
		{
			if ( scalar is not null ) scalar.Write( value );
			else
			{
				scalar = TakeBox<SharedScalar<T>>( name ) as SharedScalar<T> ?? new();
				scalar.Write( value );
				Replace( name, scalar );
			}
		}
		else if ( old is T && !IsShared( old ) ) System.Runtime.CompilerServices.Unsafe.Unbox<T>( old ) = value;
		else if ( TakeBox<T>( name ) is { } spare )
		{
			System.Runtime.CompilerServices.Unsafe.Unbox<T>( spare ) = value;
			Replace( name, spare );
		}
		else Replace( name, value );
		return true;
	}

	static object Snapshot( object value, object gate ) => value is SharedScalar scalar ? scalar.Read( gate ) : value;

	abstract class SharedScalar
	{
		public abstract object Read( object gate );
		public abstract void CopyTo( BackendParameters target, uint name );
	}

	sealed class SharedScalar<T> : SharedScalar where T : struct
	{
		public T Value { get; private set; }
		object snapshot;

		public void Write( T value )
		{
			Value = value;
			Volatile.Write( ref snapshot, null );
		}

		public override object Read( object gate )
		{
			if ( Volatile.Read( ref snapshot ) is { } published ) return published;
			lock ( gate )
			{
				if ( snapshot is not null ) return snapshot;
				object boxed = Value;
				Volatile.Write( ref snapshot, boxed );
				return boxed;
			}
		}

		public override void CopyTo( BackendParameters target, uint name ) => target.SetScalar( name, Value );
	}

	static readonly object BoxedTrue = true, BoxedFalse = false;

	static bool IsShared( object box ) => box is int number ? number >= 0 && number < BoxedCombos.Length && ReferenceEquals( box, BoxedCombos[number] ) : box is bool flag && ReferenceEquals( box, flag ? BoxedTrue : BoxedFalse );

	// The shared box for a small integer or a bool, or null
	static object SharedBox<T>( T value ) where T : struct
	{
		if ( typeof( T ) == typeof( int ) )
		{
			var number = System.Runtime.CompilerServices.Unsafe.As<T, int>( ref value );
			return number >= 0 && number < BoxedCombos.Length ? BoxedCombos[number] : null;
		}

		if ( typeof( T ) == typeof( bool ) ) return System.Runtime.CompilerServices.Unsafe.As<T, bool>( ref value ) ? BoxedTrue : BoxedFalse;
		return null;
	}

	// A texture's mip: the same one again keeps its record
	void StoreMip( StringToken name, GpuTexture texture, int mip )
	{
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && old is TextureMip same && ReferenceEquals( same.Texture, texture ) && same.Mip == mip ) return;
			Replace( name.Value, MipOf( texture, mip ) );
			Changed( IsLighting( name.Value ) );
		}
	}

	// Each texture's mips as records, made once: a pass binding a mip chain mip by mip every frame (the depth chain) makes none
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GpuTexture, TextureMip[]> textureMips = new();

	static TextureMip MipOf( GpuTexture texture, int mip )
	{
		if ( !textureMips.TryGetValue( texture, out var mips ) || mips.Length <= mip )
		{
			lock ( textureMips )
			{
				if ( !textureMips.TryGetValue( texture, out mips ) || mips.Length <= mip )
				{
					var grown = new TextureMip[Math.Max( mip + 1, texture.Mips )];
					mips?.CopyTo( grown, 0 );
					textureMips.AddOrUpdate( texture, grown );
					mips = grown;
				}
			}
		}

		return Volatile.Read( ref mips[mip] ) ?? Interlocked.CompareExchange( ref mips[mip], new TextureMip( texture, mip ), null ) ?? mips[mip];
	}

	// Privately rented sets can reuse constants once replaced. Shared sets publish immutable snapshots.
	// Under gate, up to two reusable arrays per name.
	readonly Dictionary<uint, (byte[] First, byte[] Second)> spareBytes = new();

	byte[] TakeBytes( uint name, int size )
	{
		if ( !pooled || !spareBytes.TryGetValue( name, out var spare ) ) return new byte[size];
		if ( spare.First?.Length == size )
		{
			if ( spare.Second is null ) spareBytes.Remove( name );
			else spareBytes[name] = (spare.Second, null);
			return spare.First;
		}

		if ( spare.Second?.Length == size )
		{
			spareBytes[name] = (spare.First, null);
			return spare.Second;
		}

		return new byte[size];
	}

	// Keep a name's replaced or cleared bytes to write next time, up to two
	void KeepBytes( uint name, byte[] bytes )
	{
		ref var spare = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( spareBytes, name, out _ );
		if ( ReferenceEquals( spare.First, bytes ) || ReferenceEquals( spare.Second, bytes ) ) return;
		spare = spare.First is null ? (bytes, spare.Second) : (bytes, spare.First);
	}

	// Set a value, keeping reusable storage for the same name. Hold gate.
	void Replace( uint name, object value )
	{
		if ( values.TryGet( name, out var old ) && !ReferenceEquals( old, value ) ) Keep( name, old );

		values.Set( name, value );
	}

	void Keep( uint name, object value )
	{
		if ( value is SharedScalar ) KeepBox( name, value );
		else if ( pooled )
		{
			if ( value is byte[] bytes ) KeepBytes( name, bytes );
			else if ( value is ValueType && !IsShared( value ) ) KeepBox( name, value );
		}
	}

	public override void Set( StringToken name, int value ) => Store( name, value );
	public override void Set( StringToken name, uint value ) => Store( name, value );
	public override void Set( StringToken name, float value ) => Store( name, value );
	public override void Set( StringToken name, bool value ) => Store( name, value );
	public override void Set( StringToken name, Vector2 value ) => Store( name, value );
	public override void Set( StringToken name, Vector3 value ) => Store( name, value );
	public override void Set( StringToken name, Vector4 value ) => Store( name, value );
	public override void Set( StringToken name, Vector2Int value ) => Store( name, value );
	public override void Set( StringToken name, Matrix value ) => Store( name, value );
	public override void Set( StringToken name, GpuTexture value, int mip = -1 )
	{
		if ( mip >= 0 && value is not null ) StoreMip( name, value, mip );
		else Store( name, value );
	}

	sealed record LiveTexture( Func<GpuTexture> Resolve, int Mip );

	// The bridge captures the source, not the frame-scoped view of it. Merges keep the source too.
	internal void SetLiveTexture( StringToken name, Func<GpuTexture> resolve, int mip = -1 )
	{
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && old is LiveTexture live && live.Resolve == resolve && live.Mip == mip ) return;
			Replace( name.Value, new LiveTexture( resolve, mip ) );
			Changed( IsLighting( name.Value ) );
		}
	}

	static object ResolveTexture( object value )
	{
		if ( value is not LiveTexture live ) return value;
		var texture = live.Resolve();
		return texture is not null && live.Mip >= 0 ? MipOf( texture, live.Mip ) : texture;
	}

	public override void Set( StringToken name, GpuBuffer value ) => Store( name, value );

	// Keep the ABI's marshalled size (which can differ from sizeof(T)) without asking the marshaller at every bind.
	static class ConstantSize<T> where T : unmanaged
	{
		public static readonly int Marshalled = Marshal.SizeOf<T>();
	}

	public override void SetData<T>( StringToken name, in T value )
	{
		var size = ConstantSize<T>.Marshalled;
		var length = Math.Min( System.Runtime.CompilerServices.Unsafe.SizeOf<T>(), size );
		var data = MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in value ) );

		// The same bytes again change nothing. Looked at without the lock first (the map reads safely beside a writer):
		// recording threads set the same constants for each run of draws, and took the lock to find that out
		if ( values.TryGet( name.Value, out var known ) && Holds( known, data, length, size ) ) return;
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && Holds( old, data, length, size ) ) return;

			var bytes = TakeBytes( name.Value, size );
			bytes.AsSpan( length ).Clear();
			MemoryMarshal.Write( bytes, in value );
			Replace( name.Value, bytes );
			Changed( IsLighting( name.Value ) );
		}
	}

	// Whether a value holds these bytes, zero-padded to size
	static bool Holds( object value, ReadOnlySpan<byte> data, int length, int size ) => value is byte[] current && current.Length == size
		&& current.AsSpan( 0, length ).SequenceEqual( data ) && !current.AsSpan( length ).ContainsAnyExcept( (byte)0 );

	public override void SetData( StringToken name, ReadOnlySpan<byte> data )
	{
		// The same bytes again change nothing; looked at without the lock first, as in SetData<T>
		if ( values.TryGet( name.Value, out var known ) && known is byte[] seen && seen.AsSpan().SequenceEqual( data ) ) return;
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && old is byte[] current && current.AsSpan().SequenceEqual( data ) ) return;

			var bytes = TakeBytes( name.Value, data.Length );
			data.CopyTo( bytes );
			Replace( name.Value, bytes );
			Changed( IsLighting( name.Value ) );
		}
	}

	/// <summary>Combo values boxed once: combos are small numbers.</summary>
	static readonly object[] BoxedCombos = [.. Enumerable.Range( 0, 64 ).Select( v => (object)v )];

	public override void SetCombo( StringToken name, int value )
	{
		// The same value again changes nothing; looked at without the lock first, as in SetData<T>
		if ( combos.TryGet( name.Value, out var known ) && known is int seen && seen == value ) return;
		lock ( gate )
		{
			if ( combos.TryGet( name.Value, out var current ) && current is int same && same == value ) return;
			combos.Set( name.Value, value >= 0 && value < BoxedCombos.Length ? BoxedCombos[value] : value );
			Changed();
		}
	}

	public override bool GetBool( StringToken name, bool fallback = false ) => Get( name ) is bool value ? value : fallback;

	// Object layers cache GPU bindings. Canonical snapshots can share a layer only within the same device.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BackendDevice, Dictionary<int, WeakReference<BackendParameters>>> batchSnapshots = new();
	int batchSequence, batchVersion;
	Dictionary<int, WeakReference<BackendParameters>> batchOwner;
	BackendParameters batchSnapshot;

	internal override ShaderParameters CanonicalForBatching()
	{
		// Pooled maps reuse boxes and byte arrays; layered pass parameters aren't eligible object snapshots.
		if ( pooled || Parent is not null || RenderHost.Current?.DeviceIfAny is not BackendDevice device ) return this;
		var snapshots = batchSnapshots.GetValue( device, static _ => new() );
		var version = Version;
		var before = Volatile.Read( ref batchSequence );
		if ( (before & 1) == 0 && Volatile.Read( ref batchVersion ) == version && ReferenceEquals( Volatile.Read( ref batchOwner ), snapshots ) )
		{
			var cached = Volatile.Read( ref batchSnapshot );
			if ( Volatile.Read( ref batchSequence ) == before ) return cached;
		}

		lock ( gate )
		{
			if ( pooled || Parent is not null ) return this;
			version = Version;
			if ( batchVersion == version && ReferenceEquals( batchOwner, snapshots ) ) return batchSnapshot;
			var canonical = values.Count + combos.Count == 0 ? null : InternBatchSnapshot( snapshots );
			Interlocked.Increment( ref batchSequence );
			Volatile.Write( ref batchSnapshot, canonical );
			Volatile.Write( ref batchOwner, snapshots );
			Volatile.Write( ref batchVersion, version );
			Interlocked.Increment( ref batchSequence );
			return canonical;
		}
	}

	BackendParameters InternBatchSnapshot( Dictionary<int, WeakReference<BackendParameters>> snapshots )
	{
		var hash = HashCode.Combine( MapHash( values ), MapHash( combos ) );
		lock ( snapshots )
		{
			if ( snapshots.TryGetValue( hash, out var weak ) && weak.TryGetTarget( out var existing )
				&& MapEquals( values, existing.values ) && MapEquals( combos, existing.combos ) ) return existing;

			var snapshot = new BackendParameters();
			CopyMap( values, snapshot.values );
			CopyMap( combos, snapshot.combos );
			if ( snapshots.Count >= 4096 ) snapshots.Clear();
			snapshots[hash] = new WeakReference<BackendParameters>( snapshot );
			return snapshot;
		}
	}

	static int MapHash( AttributeMap map )
	{
		var hash = 0;
		for ( int i = 0; i < map.Slots; ++i )
		{
			if ( !map.At( i, out var key, out var value ) ) continue;
			var entry = Snapshot( value, map.Gate ) switch
			{
				byte[] bytes => ByteHash( bytes ),
				ValueType scalar => scalar.GetHashCode(),
				_ => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode( value )
			};
			// Addition deliberately disregards insertion/slot order; exact comparison below resolves any collisions.
			hash = unchecked(hash + HashCode.Combine( key, entry ));
		}
		return HashCode.Combine( map.Count, hash );
	}

	static int ByteHash( ReadOnlySpan<byte> bytes )
	{
		var hash = new HashCode();
		hash.AddBytes( bytes );
		return hash.ToHashCode();
	}

	static bool MapEquals( AttributeMap left, AttributeMap right )
	{
		if ( left.Count != right.Count ) return false;
		for ( int i = 0; i < left.Slots; ++i )
		{
			if ( !left.At( i, out var key, out var value ) ) continue;
			if ( !right.TryGet( key, out var other ) || !SameBatchValue( Snapshot( value, left.Gate ), Snapshot( other, right.Gate ) ) ) return false;
		}
		return true;
	}

	static bool SameBatchValue( object value, object other )
	{
		if ( ReferenceEquals( value, other ) ) return true;
		return value switch
		{
			byte[] a when other is byte[] b => a.AsSpan().SequenceEqual( b ),
			float a when other is float b => SameBits( a, b ),
			Vector2 a when other is Vector2 b => SameBits( a, b ),
			Vector3 a when other is Vector3 b => SameBits( a, b ),
			Vector4 a when other is Vector4 b => SameBits( a, b ),
			Matrix a when other is Matrix b => SameBits( a, b ),
			int or uint or bool or Vector2Int => value.Equals( other ),
			_ => false
		};
	}

	static bool SameBits<T>( in T a, in T b ) where T : unmanaged
		=> System.Runtime.InteropServices.MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in a ) )
			.SequenceEqual( System.Runtime.InteropServices.MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in b ) ) );

	static void CopyMap( AttributeMap source, AttributeMap snapshot )
	{
		for ( int i = 0; i < source.Slots; ++i )
		{
			if ( !source.At( i, out var key, out var value ) ) continue;
			// A source later returned to the parameter pool can rewrite its boxes and bytes.
			var copy = value switch
			{
				SharedScalar scalar => scalar.Read( source.Gate ),
				byte[] a => a.ToArray(),
				int a => (object)a,
				uint a => a,
				float a => a,
				Vector2 a => a,
				Vector3 a => a,
				Vector4 a => a,
				Vector2Int a => a,
				Matrix a => a,
				_ => value
			};
			snapshot.Set( key, copy );
		}
	}

	static readonly uint BakedLightingName = new StringToken( "BakedLightingConstantBuffer_t" ).Value;
	static readonly uint ProbeVolumeName = new StringToken( "PerBatchLightProbeVolumeConstantBuffer_t" ).Value;
	static bool IsLighting( uint name ) => name == BakedLightingName || name == ProbeVolumeName;
	int lightingVersion = NextStamp();
	int lightingFreeVersion = -1;
	long lightingFreeKey;
	long lightingFreeParent;
	bool lightingFreeInherited;

	// Odd while the two above are written: read without the lock when even and the same before and after (every recording
	// thread asks for it per run of draws, and the lock kept them waiting on each other)
	int lightingFreeSequence;

	/// <summary>
	/// The same for parameters that hold the same values but for their lightmap and light probe volume constants, which GPU-driven variants
	/// read from a record per draw: draws whose attributes differ only in those share a
	/// bucket. A hash of the rest, its count in the top half.
	/// </summary>
	internal long LightingFreeKey
	{
		get
		{
			// Visit the parent before taking the local gate; its lighting-only edits keep the same key.
			var inherited = Parent?.LightingFreeKey;
			var current = Volatile.Read( ref lightingVersion );
			var before = Volatile.Read( ref lightingFreeSequence );
			if ( (before & 1) == 0 )
			{
				var version = Volatile.Read( ref lightingFreeVersion );
				var key = Volatile.Read( ref lightingFreeKey );
				if ( version == current && SameLightingParent( inherited ) && Volatile.Read( ref lightingFreeSequence ) == before ) return key;
			}

			lock ( gate )
			{
				current = lightingVersion;
				if ( lightingFreeVersion == current && SameLightingParent( inherited ) ) return lightingFreeKey;

				var valuesHash = LightingMapHash( values, filter: true, out int valueCount );
				var combosHash = LightingMapHash( combos, filter: false, out int comboCount );
				var hash = HashCode.Combine( valuesHash, combosHash, inherited );
				var made = (long)(valueCount + comboCount) << 32 | (uint)hash;
				Interlocked.Increment( ref lightingFreeSequence );
				lightingFreeKey = made;
				lightingFreeVersion = current;
				lightingFreeParent = inherited.GetValueOrDefault();
				lightingFreeInherited = inherited.HasValue;
				Interlocked.Increment( ref lightingFreeSequence );
				return made;
			}
		}
	}

	bool SameLightingParent( long? inherited )
		=> Volatile.Read( ref lightingFreeInherited ) == inherited.HasValue && Volatile.Read( ref lightingFreeParent ) == inherited.GetValueOrDefault();

	// Fold completed entry hashes commutatively so insertion order is irrelevant, without sorting or retaining references.
	static int LightingMapHash( AttributeMap map, bool filter, out int count )
	{
		uint sum = 0, mixed = 0;
		count = 0;
		for ( int i = 0; i < map.Slots; i++ )
		{
			if ( !map.At( i, out var name, out var value ) || (filter && IsLighting( name )) ) continue;
			value = Snapshot( value, map.Gate );
			var hash = unchecked((uint)HashCode.Combine( name, value is byte[] bytes ? ByteHash( bytes ) : value?.GetHashCode() ?? 0 ));
			sum = unchecked(sum + hash);
			mixed ^= System.Numerics.BitOperations.RotateLeft( hash, (int)(hash & 31) );
			count++;
		}
		return HashCode.Combine( sum, mixed, count );
	}

	/// <summary>What material objects keep of these as an object's attributes (<see cref="ObjectLayer"/>), made when first set.</summary>
	internal ObjectLayer Layer;

	/// <summary>The names of the values set here and above, and the combos with their values (the nearest wins).</summary>
	internal void Names( HashSet<uint> values, Dictionary<uint, int> combosSet )
	{
		lock ( gate )
		{
			for ( int i = 0; i < this.values.Slots; i++ )
			{
				if ( this.values.At( i, out var key, out _ ) ) values.Add( key );
			}

			for ( int i = 0; i < combos.Slots; i++ )
			{
				if ( combos.At( i, out var key, out var value ) ) combosSet.TryAdd( key, (int)value );
			}
		}

		Parent?.Names( values, combosSet );
	}

	/// <summary>The textures set here (not a parent's), into <paramref name="into"/>.</summary>
	internal void TexturesInto( List<BackendTexture> into )
	{
		lock ( gate )
		{
			for ( int i = 0; i < values.Slots; i++ )
			{
				if ( !values.At( i, out _, out var value ) ) continue;
				if ( ResolveTexture( value ) is BackendTexture texture ) into.Add( texture );
			}
		}
	}

	public override void MergeTo( ShaderParameters target )
	{
		var into = (BackendParameters)target;
		if ( ReferenceEquals( into, this ) ) return;

		var first = mergeOrder < into.mergeOrder ? this : into;
		var second = first == this ? into : this;
		lock ( first.gate )
		{
			lock ( second.gate )
			{
				var affectsLightingKey = combos.Count != 0;
				for ( int i = 0; i < values.Slots; i++ )
				{
					if ( !values.At( i, out var key, out var value ) ) continue;
					affectsLightingKey |= !IsLighting( key );
					switch ( value )
					{
						case byte[] bytes:
							var copy = into.TakeBytes( key, bytes.Length );
							bytes.CopyTo( copy, 0 );
							into.Replace( key, copy );
							break;
						case SharedScalar scalar: scalar.CopyTo( into, key ); break;
						case int n when !IsShared( value ): into.SetScalar( key, n ); break;
						case uint n: into.SetScalar( key, n ); break;
						case float n: into.SetScalar( key, n ); break;
						case Vector2 v: into.SetScalar( key, v ); break;
						case Vector3 v: into.SetScalar( key, v ); break;
						case Vector4 v: into.SetScalar( key, v ); break;
						case Vector2Int v: into.SetScalar( key, v ); break;
						case Matrix m: into.SetScalar( key, m ); break;
						default: into.Replace( key, value ); break;
					}
				}

				for ( int i = 0; i < combos.Slots; i++ )
				{
					if ( combos.At( i, out var key, out var value ) ) into.combos.Set( key, value );
				}
				into.Changed( lightingOnly: !affectsLightingKey );
			}
		}
	}

	// Keep up to two detached scalar slots (or private boxes) per name for later writes of the same type.
	readonly Dictionary<uint, (object First, object Second)> spareBoxes = new();

	// A spare of the name's that holds the requested type, taken. Hold gate.
	object TakeBox<T>( uint name )
	{
		if ( !spareBoxes.TryGetValue( name, out var spare ) ) return null;
		if ( spare.First is T )
		{
			if ( spare.Second is null ) spareBoxes.Remove( name );
			else spareBoxes[name] = (spare.Second, null);
			return spare.First;
		}

		if ( spare.Second is T )
		{
			spareBoxes[name] = (spare.First, null);
			return spare.Second;
		}

		return null;
	}

	// Keep a box no value holds now, up to two a name. Hold gate
	void KeepBox( uint name, object box )
	{
		ref var spare = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( spareBoxes, name, out _ );
		if ( ReferenceEquals( spare.First, box ) || ReferenceEquals( spare.Second, box ) ) return;
		spare = spare.First is null ? (box, spare.Second) : (box, spare.First);
	}

	// Whether this is a pooled set (Recycle): read only by the pass using it, so its boxes are written in place
	bool pooled;

	internal override void Recycle()
	{
		lock ( gate )
		{
			pooled = true;
			ClearKeeping();
		}
	}

	public override void Clear()
	{
		lock ( gate ) ClearKeeping();
	}

	// Retain reusable storage for names set again after clearing. Hold gate.
	void ClearKeeping()
	{
		for ( int i = 0; i < values.Slots; i++ )
			if ( values.At( i, out var key, out var value ) ) Keep( key, value );

		values.Clear();
		combos.Clear();
		Changed();
	}
}

/// <summary>
/// A material: an s&amp;box shader (<c>.shader_c</c>) with a compiled material's parameters and textures, or the
/// shader's defaults, plus values set in code. Variants are picked per mode and dynamic combos and kept. Changing it
/// (<see cref="Set(string, float[])"/>, <see cref="SetTexture"/>, <see cref="Reload"/>) moves <see cref="Version"/> on,
/// which makes its material objects again the next time it draws.
/// </summary>
internal sealed class BackendMaterial : GpuMaterial, IStreamDependent
{
	// Variants by key, read without a lock by every recording thread: replaced whole under variantsGate when one is added
	Dictionary<string, ShaderVariant> variants = new();
	readonly object variantsGate = new();
	long sourceRevision;
	internal Action<ShaderVariant> RetireVariant { get; set; }

	internal void RefreshShaderRevision( ShaderLibrary library )
	{
		while ( Shader is { } shader && library.Modules is { } modules )
		{
			var revision = modules.RevisionOf( shader );
			if ( revision == Volatile.Read( ref sourceRevision ) ) return;

			// A standalone shader's modes and combo declarations come from the module, too.
			var replacement = shader.ModuleOnly ? modules.Describe( shader.Name ) : shader;
			Dictionary<string, ShaderVariant> classic;
			Dictionary<string, PulledVariant> pulled;
			lock ( variantsGate )
			{
				if ( !ReferenceEquals( Shader, shader ) || modules.RevisionOf( shader ) != revision ) continue;
				if ( revision == sourceRevision ) return;
				if ( replacement is not null && !ReferenceEquals( replacement, shader ) )
				{
					Inputs = shaderInputs.GetValue( replacement, static s => new ShaderInputs( s ) );
					Features = FeatureValues( replacement, File, featuresSetInCode );
					drawsTwoSided = TwoSidedValue( replacement, File, featuresSetInCode, Features );
				}
				(classic, pulled) = (variants, gpuDrivenVariants);
				Volatile.Write( ref variants, new() );
				ClearPulledVariants();
				Volatile.Write( ref needsStencil, -1 );
				loads++;
				Interlocked.Increment( ref layoutVersion );
				Interlocked.Increment( ref version );
				Volatile.Write( ref sourceRevision, revision );
			}

			if ( RetireVariant is { } retire )
			{
				foreach ( var variant in classic.Values )
					if ( variant is not null ) retire( variant );
				foreach ( var entry in pulled.Values )
					if ( entry.Variant is { } variant ) retire( variant );
			}
			Restamp();
			return;
		}
	}
	// Read without a lock by every recording thread (each material record asks for every constant): replaced whole, under valuesGate, when a value is set
	Dictionary<string, float[]> values;
	readonly object valuesGate = new();
	int version;

	public BackendMaterial( string name, ShaderFile shader, MaterialFile file, Dictionary<string, BackendTexture> textures, Dictionary<string, float[]> values = null )
	{
		Name = name;
		this.values = values ?? new( StringComparer.OrdinalIgnoreCase );
		Load( shader, file, textures );
	}

	void Load( ShaderFile shader, MaterialFile file, Dictionary<string, BackendTexture> textures )
	{
		Inputs = shader is null ? null : shaderInputs.GetValue( shader, static s => new ShaderInputs( s ) );
		File = file;
		Textures = textures ?? new( StringComparer.OrdinalIgnoreCase );
		Streamed();

		Features = FeatureValues( shader, file, featuresSetInCode );
		drawsTwoSided = TwoSidedValue( shader, file, featuresSetInCode, Features );
	}

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderFile, ShaderInputs> shaderInputs = new();

	/// <summary>
	/// The names and tokens used to choose a variant, in shader key order. The specialization attributes are the compiled
	/// programs' (<paramref name="specialization"/> when given: those and the module stages' too, <see cref="Widen"/>).
	/// </summary>
	internal sealed class ShaderInputs( ShaderFile shader, IEnumerable<string> specialization = null )
	{
		public readonly ShaderFile Shader = shader;

		public readonly (string Name, StringToken Token)[] Combos = new[] { ShaderProgramType.Vertex, ShaderProgramType.Pixel }
			.SelectMany( t => shader[t]?.DynamicCombos ?? [] )
			.Select( c => (c.Name, BackendContext.Token( c.Name )) ).ToArray();

		public readonly (string Name, StringToken Token)[] Specialization = (specialization ?? new[] { ShaderProgramType.Vertex, ShaderProgramType.Pixel, ShaderProgramType.Compute }
			.SelectMany( t => shader[t]?.Variables ?? [] )
			.Where( v => v.Register == RegisterType.Specialization && v.Source == VariableSource.Attribute && !string.IsNullOrEmpty( v.Attribute ) )
			.Select( v => v.Attribute )).Distinct( StringComparer.Ordinal )
			.Select( name => (name, BackendContext.Token( name )) ).ToArray();

		/// <summary>Whether a variant's choice reads this attribute.</summary>
		public bool Keys( string attribute )
		{
			foreach ( var (name, _) in Specialization )
			{
				if ( string.Equals( name, attribute, StringComparison.Ordinal ) ) return true;
			}

			return false;
		}
	}

	internal ShaderInputs Inputs { get; private set; }

	/// <summary>The shader, or null when there's no compiled one: draws with it are skipped.</summary>
	public ShaderFile Shader => Inputs?.Shader;

	/// <summary>The compiled material, or null for a material made from a shader.</summary>
	public MaterialFile File { get; private set; }

	/// <summary>The shader version the material was compiled for (<c>Source( ShaderVersion )</c>); 0 without a file.</summary>
	public int ShaderVersion => File?.ShaderVersion ?? 0;

	/// <summary>Feature values (<c>F_*</c>), by the shader's feature index.</summary>
	public int[] Features { get; private set; }

	/// <summary>Textures by shader variable (<c>g_tColor</c>).</summary>
	public Dictionary<string, BackendTexture> Textures { get; private set; }

	/// <summary>Moves on whenever a value, texture or the material itself changes.</summary>
	public int Version => Volatile.Read( ref version );

	/// <summary>
	/// Moves on when <see cref="Version"/> does but for values set in code: what its material objects are made from (its
	/// textures, shader and file). A change of values alone gives them new constants (<see cref="ValuesVersion"/>) instead of
	/// making them again: code that sets a material's values every frame (a weapon's glow) made every object of it every frame.
	/// </summary>
	public int LayoutVersion => Volatile.Read( ref layoutVersion );

	/// <summary>Moves on whenever a value is set in code (<see cref="Set(string, float[])"/>).</summary>
	public int ValuesVersion => Volatile.Read( ref valuesVersion );

	int layoutVersion, valuesVersion;

	/// <summary>The material's value of a variable: set in code, else the compiled material's; null for the shader's default.</summary>
	public float[] Value( string variable ) => Volatile.Read( ref values ).TryGetValue( variable, out var value ) ? value : File?.Value( variable );

	/// <summary>Set a variable's value in code, over the compiled material's, as <c>Material.Set</c> does.</summary>
	public void Set( string variable, float[] value )
	{
		lock ( valuesGate )
		{
			// The same values again (code that sets a material's values every frame) keep its material objects
			if ( values.TryGetValue( variable, out var current ) && !ReferenceEquals( current, value ) && current is not null && value is not null && current.AsSpan().SequenceEqual( value ) ) return;
			Store( variable, value );
		}

		Interlocked.Increment( ref valuesVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>
	/// <see cref="Set(string, float[])"/> from a span: the same values again change nothing and allocate nothing; changed ones
	/// are a new array, since what draws may still hold the old one.
	/// </summary>
	public void Set( string variable, ReadOnlySpan<float> value )
	{
		lock ( valuesGate )
		{
			// Replaced whole, as the recording threads read it without a lock
			if ( values.TryGetValue( variable, out var current ) && current is not null && current.AsSpan().SequenceEqual( value ) ) return;
			Store( variable, value.ToArray() );
		}

		Interlocked.Increment( ref valuesVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>
	/// Under valuesGate: a variable already held is set in place (one reference written, which lock-free readers see whole);
	/// a new one goes in a copy of the dictionary, swapped in, as adding to the one being read could resize it under them.
	/// </summary>
	void Store( string variable, float[] value )
	{
		if ( values.ContainsKey( variable ) ) values[variable] = value;
		else Volatile.Write( ref values, new Dictionary<string, float[]>( values, values.Comparer ) { [variable] = value } );
	}

	/// <summary>Set a texture variable (<c>g_tColor</c>), as <c>Material.Set</c> does with a texture.</summary>
	public void SetTexture( string variable, BackendTexture texture )
	{
		if ( Textures.TryGetValue( variable, out var current ) && ReferenceEquals( current, texture ) ) return;

		var textures = new Dictionary<string, BackendTexture>( Textures, StringComparer.OrdinalIgnoreCase ) { [variable] = texture };
		Textures = textures;
		Streamed();
		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>The texture sizes its draws ask for, for its streamed textures.</summary>
	internal MaterialAsks Asks { get; } = new();

	// Its streamed textures, which ask for mips through it
	void Streamed()
	{
		List<StreamedTexture> streamed = null;
		foreach ( var texture in Textures.Values )
		{
			if ( texture?.Stream is not { } stream ) continue;
			(streamed ??= new()).Add( stream );
		}

		Asks.Textures = streamed?.ToArray();
	}

	void IStreamDependent.TexturesChanged()
	{
		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>
	/// Take a material's new compiled form, after its file (or its shader) changed on disk: values set in code stay.
	/// Call between frames.
	/// </summary>
	public void Reload( ShaderFile shader, MaterialFile file, Dictionary<string, BackendTexture> textures )
	{
		lock ( variantsGate )
		{
			Volatile.Write( ref variants, new() );
			ClearPulledVariants();
			Load( shader, file, textures );
			needsLightProbe = 0;
			Volatile.Write( ref needsStencil, -1 );
			loads++;
		}

		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
		Restamp();
	}

	/// <summary>Moves on with every <see cref="Reload"/>, so a variant made from what was loaded before isn't kept.</summary>
	int loads;

	/// <summary>The library its device's draws take its variants from, which <see cref="NeedsStencil"/> reads.</summary>
	internal ShaderLibrary Library { get; set; }

	int needsStencil = -1;

	/// <summary>
	/// Set feature values (<c>F_*</c>) in code over the compiled material's, as <c>Material.SetFeature</c> does: the
	/// material's variants are made again with them, as native reloads its static combos. Call between frames.
	/// </summary>
	public void SetFeatures( IReadOnlyDictionary<string, int> features )
	{
		bool sidesChanged;
		lock ( variantsGate )
		{
			if ( SameFeatures( featuresSetInCode, features ) ) return;
			featuresSetInCode = features is { Count: > 0 } ? new Dictionary<string, int>( features, StringComparer.OrdinalIgnoreCase ) : null;
			var next = FeatureValues( Shader, File, featuresSetInCode );
			var twoSided = TwoSidedValue( Shader, File, featuresSetInCode, next );
			sidesChanged = twoSided != drawsTwoSided;
			if ( Features is { } current && current.AsSpan().SequenceEqual( next ) && !sidesChanged ) return;

			Volatile.Write( ref variants, new() );
			ClearPulledVariants();
			Features = next;
			drawsTwoSided = twoSided;
			needsLightProbe = 0;
			Volatile.Write( ref needsStencil, -1 );
			loads++;
		}

		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
		Restamp();

		// Which depth-only material its fast path takes, and whether it takes one: its features (an alpha test set in code) changed
		DepthOnlyMayHaveChanged();
	}

	// Feature values set in code (SetFeatures), over the file's
	Dictionary<string, int> featuresSetInCode;

	static bool SameFeatures( Dictionary<string, int> current, IReadOnlyDictionary<string, int> features )
	{
		if ( (current?.Count ?? 0) != (features?.Count ?? 0) ) return false;
		foreach ( var (name, value) in features ?? new Dictionary<string, int>() )
		{
			if ( current is null || !current.TryGetValue( name, out var known ) || known != value ) return false;
		}

		return true;
	}

	/// <summary>
	/// A material's feature values (<c>F_*</c>) by the shader's feature index, from its file, with those set in code
	/// (<paramref name="setInCode"/>) over them.
	/// </summary>
	internal static int[] FeatureValues( ShaderFile shader, MaterialFile file, IReadOnlyDictionary<string, int> setInCode = null )
	{
		var features = new int[shader?.Features?.StaticCombos.Length ?? 0];
		foreach ( var (parameter, value) in file?.Ints ?? new Dictionary<string, int>() )
		{
			var index = shader?.FeatureIndex( parameter ) ?? -1;
			if ( index >= 0 ) features[index] = value;
		}

		foreach ( var (parameter, value) in setInCode ?? new Dictionary<string, int>() )
		{
			var index = shader?.FeatureIndex( parameter ) ?? -1;
			if ( index >= 0 ) features[index] = value;
		}

		// The shader's feature rules, as native applies them to a material's values: Allow1( F_CLOTH_SHADING, F_METALNESS_TEXTURE )
		// keeps cloth when a material sets both (Needlestack's gloves)
		if ( shader?.Features is { } program ) ShaderRule.Apply( program.StaticRules, ShaderRuleType.Feature, features );
		return features;
	}

	/// <summary>The material key a two-sided material sets, whether or not its shader declares it.</summary>
	internal const string RenderBackfaces = "F_RENDER_BACKFACES";

	/// <summary>
	/// Whether a material draws both faces: its <c>F_RENDER_BACKFACES</c> among <paramref name="features"/> (after the shader's
	/// feature rules) when its shader declares it, else set in code over its file's: no shader has to declare it.
	/// </summary>
	internal static bool TwoSidedValue( ShaderFile shader, MaterialFile file, IReadOnlyDictionary<string, int> setInCode, int[] features )
	{
		var index = shader?.FeatureIndex( RenderBackfaces ) ?? -1;
		if ( index >= 0 && index < features.Length ) return features[index] != 0;

		int? value = null;
		foreach ( var (name, v) in file?.Ints ?? new Dictionary<string, int>() )
			if ( string.Equals( name, RenderBackfaces, StringComparison.OrdinalIgnoreCase ) ) value = v;
		foreach ( var (name, v) in setInCode ?? new Dictionary<string, int>() )
			if ( string.Equals( name, RenderBackfaces, StringComparison.OrdinalIgnoreCase ) ) value = v;
		return value is not null and not 0;
	}

	/// <summary>
	/// Its <c>F_RENDER_BACKFACES</c> (<see cref="TwoSidedValue"/>): every variant it draws with is two-sided
	/// (<see cref="ShaderVariant.TwoSided"/>), and its depth never takes the shared depth-only material, which culls.
	/// </summary>
	public override bool DrawsTwoSided => Volatile.Read( ref drawsTwoSided );

	bool drawsTwoSided;

	/// <summary>The modes <see cref="NeedsStencil"/> reads.</summary>
	internal static readonly string[] StencilModes = ["Forward", "Depth"];

	/// <summary>
	/// Read what <see cref="NeedsStencil"/> will for a material of <paramref name="shader"/> and <paramref name="file"/>, on a
	/// worker while it loads, so the first read on the main thread finds a pass module's lines preprocessed.
	/// </summary>
	internal static void ReadStencilAhead( ShaderLibrary library, ShaderFile shader, MaterialFile file )
	{
		if ( shader is null || StencilFromVariants ) return;
		var features = FeatureValues( shader, file );
		foreach ( var mode in StencilModes )
		{
			try
			{
				library.NeedsStencil( shader, mode, features );
			}
			catch ( Exception e ) when ( e is System.IO.InvalidDataException or KeyNotFoundException )
			{
				// Read again on the main thread, which skips it the same way
			}
		}
	}

	/// <summary>
	/// Whether <see cref="NeedsStencil"/> makes the forward and depth variants to read their state, as it did, rather than
	/// reading the state alone (<see cref="ShaderLibrary.PixelState(ShaderFile, string, ReadOnlySpan{int})"/>). For comparisons.
	/// </summary>
	public static bool StencilFromVariants { get; set; }

	/// <summary>
	/// Whether its forward or depth variant (no dynamic combos set, as the scene's meshes mostly draw it) needs a stencil:
	/// <see cref="ShaderPipelineState.NeedsStencil"/>, read from the shader without making the variants
	/// (<see cref="ShaderLibrary.NeedsStencil(ShaderFile, string, ReadOnlySpan{int}, out bool)"/>). Read once, then kept until
	/// it's loaded again; not kept while its shader recompiles in the background.
	/// </summary>
	public override bool NeedsStencil
	{
		get
		{
			if ( Library is not { } library || Shader is null ) return false;
			RefreshShaderRevision( library );
			var known = Volatile.Read( ref needsStencil );
			if ( known >= 0 ) return known != 0;

			ShaderFile shader;
			int[] features;
			int loaded;
			lock ( variantsGate ) (shader, features, loaded) = (Shader, Features, loads);

			var needs = false;
			var pending = false;
			using var zone = Zones.StencilCheck.Start();
			foreach ( var mode in StencilModes )
			{
				try
				{
					if ( StencilFromVariants )
					{
						needs |= Variant( library, mode, mode, static _ => null, static _ => null )?.State.NeedsStencil == true;
						continue;
					}

					needs |= library.NeedsStencil( shader, mode, features, out var upgrading );
					pending |= upgrading;
				}
				catch ( System.IO.InvalidDataException )
				{
					// A mode whose combo wasn't compiled doesn't draw
				}
			}

			if ( !pending )
				lock ( variantsGate )
					if ( loaded == loads ) Volatile.Write( ref needsStencil, needs ? 1 : 0 );
			return needs;
		}
	}

	/// <summary>A variant for a mode and dynamic combo values, made once.</summary>
	public ShaderVariant Variant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes )
		=> Variant( library, mode, key, combos, attributes, out _ );

	internal ShaderVariant Variant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes, out bool pending )
		=> Variant( library, mode, key, null, combos, attributes, out pending, out _ );

	/// <summary>
	/// <see cref="Variant(ShaderLibrary, string, string, Func{string, int?}, Func{string, int?})"/> for a key made from
	/// <paramref name="keyed"/>, the inputs as they were (null: whatever they are): <paramref name="stale"/>, and nothing
	/// looked up, made or kept, when they've been widened since (<see cref="Widen"/>), so the key no longer tells apart what
	/// it must; the caller makes its key again.
	/// </summary>
	internal ShaderVariant Variant( ShaderLibrary library, string mode, string key, ShaderInputs keyed, Func<string, int?> combos, Func<string, int?> attributes, out bool pending, out bool stale )
	{
		pending = false;
		RefreshShaderRevision( library );
		stale = keyed is not null && !ReferenceEquals( keyed, Inputs );
		if ( stale ) return null;
		if ( Volatile.Read( ref variants ).TryGetValue( key, out var known ) ) return known;

		ShaderFile shader;
		int[] features;
		int loaded;
		bool twoSided;
		ShaderInputs inputs;
		lock ( variantsGate ) (shader, features, loaded, twoSided, inputs) = (Shader, Features, loads, drawsTwoSided, Inputs);
		stale = keyed is not null && !ReferenceEquals( keyed, inputs );
		if ( stale ) return null;

		// Made outside the lock: making one loads the shader's combos and reads the attributes, which take locks of their own.
		// Not kept while its module compiles: its programs draw until then. A two-sided material's is two-sided whatever its
		// shader's state says
		ShaderVariant variant;
		var asked = new AskedAttributes( inputs, attributes );
		using ( Zones.VariantLoad.Start() ) variant = library.Variant( shader, mode, features, combos, attributes is null ? null : asked.Lookup, false, out pending );
		if ( twoSided ) variant = variant?.TwoSided;
		if ( pending && variant is null ) compilingOnThisThread = true;
		if ( Widen( inputs, asked.Missing ) ) return variant;
		return pending ? variant : Keep( ref variants, key, variant, loaded );
	}

	/// <summary>
	/// The attributes a variant's making read that its material's key doesn't (<see cref="ShaderInputs.Specialization"/>):
	/// the <c>SpecializedConstant()</c> slots of a stage compiled from a module, which the shader's compiled programs, made by
	/// an older compiler, may not list (Little Railways' floor's has no <c>DDGI_Enabled</c>).
	/// </summary>
	sealed class AskedAttributes( ShaderInputs inputs, Func<string, int?> attributes )
	{
		public List<string> Missing;

		public int? Lookup( string name )
		{
			if ( inputs is not null && !inputs.Keys( name ) && !(Missing ??= []).Contains( name ) ) Missing.Add( name );
			return attributes?.Invoke( name );
		}
	}

	/// <summary>
	/// Key the material's variants on attributes a variant read that its key didn't (<see cref="AskedAttributes"/>), for every
	/// material of its shader: a variant made with them isn't kept under a key that doesn't tell their values apart, and those
	/// made before are dropped. True when it widened, so the variant just made isn't kept.
	/// </summary>
	internal bool Widen( ShaderInputs inputs, List<string> missing )
	{
		if ( missing is null || inputs is null ) return false;

		lock ( variantsGate )
		{
			if ( !ReferenceEquals( Inputs, inputs ) ) return true;

			// Another material of the shader may have widened it already
			ShaderInputs widened;
			lock ( shaderInputs )
			{
				if ( !shaderInputs.TryGetValue( inputs.Shader, out widened ) || ReferenceEquals( widened, inputs ) || !missing.TrueForAll( widened.Keys ) )
				{
					widened = new ShaderInputs( inputs.Shader, inputs.Specialization.Select( s => s.Name ).Concat( missing ) );
					shaderInputs.AddOrUpdate( inputs.Shader, widened );
				}
			}

			Inputs = widened;
			Volatile.Write( ref variants, new() );
			ClearPulledVariants();
			Volatile.Write( ref needsStencil, -1 );
			loads++;
		}

		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
		Restamp();
		return true;
	}

	[ThreadStatic] static bool compilingOnThisThread;

	/// <summary>
	/// Whether a variant asked for on this thread since the last call had nothing to draw because its shader's
	/// module was still compiling (a package shader's, made from its embedded source); cleared by the call. A draw that drew
	/// nothing asks, to draw the stand-in instead (<see cref="BackendDevice.CompilingStandInFor"/>).
	/// </summary>
	internal static bool TakeCompiling()
	{
		var was = compilingOnThisThread;
		compilingOnThisThread = false;
		return was;
	}

	readonly record struct PulledSource( ShaderFile Owner, ShaderFile Form, long Revision );
	sealed class PulledMode( PulledSource source, long generation )
	{
		public readonly PulledSource Source = source;
		public long Generation = generation;
	}
	readonly record struct PulledVariant( ShaderVariant Variant, PulledMode Mode );

	Dictionary<string, PulledVariant> gpuDrivenVariants = new();
	readonly Dictionary<string, PulledMode> gpuDrivenModes = new( StringComparer.OrdinalIgnoreCase );

	// Hold variantsGate. Keep old snapshots readable for the recording threads that already took them.
	void ClearPulledVariants()
	{
		Volatile.Write( ref gpuDrivenVariants, new() );
		gpuDrivenModes.Clear();
	}

	static PulledSource ResolvePulledSource( ShaderLibrary library, ShaderFile shader, string mode )
	{
		try
		{
			var owner = library.GpuDrivenOwner( shader, mode );
			var revision = owner is { ModuleOnly: true } ? library.Modules?.RevisionOf( owner ) ?? 0 : 0;
			return new( owner, library.GpuDriven( owner ), revision );
		}
		catch ( System.IO.InvalidDataException )
		{
			return default;
		}
	}

	// Hold variantsGate. A rewritten sibling invalidates every key using that generation, but a mode which now resolves
	// to a different owner need only drop its own keys.
	List<ShaderVariant> ReplacePulledSource( PulledMode previous, PulledSource next )
	{
		bool Replaced( PulledMode mode ) => ReferenceEquals( mode, previous )
			|| (next.Owner is not null && ReferenceEquals( previous.Source.Owner, next.Owner ) && mode.Source == previous.Source);

		foreach ( var entry in gpuDrivenModes )
			if ( Replaced( entry.Value ) ) gpuDrivenModes.Remove( entry.Key );

		List<ShaderVariant> retired = null;
		Dictionary<string, PulledVariant> kept = null;
		foreach ( var (key, entry) in gpuDrivenVariants )
		{
			if ( !Replaced( entry.Mode ) ) continue;
			(kept ??= new( gpuDrivenVariants )).Remove( key );
			if ( entry.Variant is { } variant ) (retired ??= []).Add( variant );
		}
		if ( kept is not null ) Volatile.Write( ref gpuDrivenVariants, kept );
		return retired;
	}

	/// <summary>Whether a variant is kept under <paramref name="key"/> (<paramref name="gpuDriven"/>: a GPU-driven one), for tests.</summary>
	internal bool Keeps( string key, bool gpuDriven = false ) => gpuDriven
		? Volatile.Read( ref gpuDrivenVariants ).ContainsKey( key )
		: Volatile.Read( ref variants ).ContainsKey( key );

	/// <summary>Add a variant made from load <paramref name="loaded"/> to a map, unless another got there first: the one kept.</summary>
	ShaderVariant Keep( ref Dictionary<string, ShaderVariant> map, string key, ShaderVariant variant, int loaded )
	{
		lock ( variantsGate )
		{
			if ( loaded != loads ) return variant;
			if ( map.TryGetValue( key, out var known ) ) return known;
			Volatile.Write( ref map, new Dictionary<string, ShaderVariant>( map ) { [key] = variant } );
			return variant;
		}
	}

	/// <summary>
	/// The same variant from the shader's GPU-driven file (<see cref="ShaderLibrary.GpuDriven"/>), made once; null when
	/// there's none or it lacks the combo.
	/// </summary>
	public ShaderVariant GpuDrivenVariant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes )
		=> GpuDrivenVariant( library, mode, key, combos, attributes, out _ );

	internal ShaderVariant GpuDrivenVariant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes, out bool pending )
		=> GpuDrivenVariant( library, mode, key, null, combos, attributes, out pending, out _ );

	/// <summary><see cref="GpuDrivenVariant(ShaderLibrary, string, string, Func{string, int?}, Func{string, int?})"/> for a key made from <paramref name="keyed"/>, as <see cref="Variant(ShaderLibrary, string, string, ShaderInputs, Func{string, int?}, Func{string, int?}, out bool, out bool)"/>.</summary>
	internal ShaderVariant GpuDrivenVariant( ShaderLibrary library, string mode, string key, ShaderInputs keyed, Func<string, int?> combos, Func<string, int?> attributes, out bool pending, out bool stale )
	{
		pending = false;
		while ( true )
		{
			RefreshShaderRevision( library );
			stale = keyed is not null && !ReferenceEquals( keyed, Inputs );
			if ( stale ) return null;
			if ( Volatile.Read( ref gpuDrivenVariants ).TryGetValue( key, out var known )
				&& Volatile.Read( ref known.Mode.Generation ) == library.FilesGeneration )
				return known.Variant;

			ShaderFile shader;
			int[] features;
			int loaded;
			bool twoSided;
			ShaderInputs inputs;
			PulledMode checkedMode;
			var generation = library.FilesGeneration;
			lock ( variantsGate )
			{
				(shader, features, loaded, twoSided, inputs) = (Shader, Features, loads, drawsTwoSided, Inputs);
				checkedMode = gpuDrivenModes.GetValueOrDefault( mode );
			}
			stale = keyed is not null && !ReferenceEquals( keyed, inputs );
			if ( stale ) return null;

			if ( checkedMode is null || Volatile.Read( ref checkedMode.Generation ) != generation )
			{
				var source = ResolvePulledSource( library, shader, mode );
				List<ShaderVariant> retired = null;
				lock ( variantsGate )
				{
					if ( loaded != loads || generation != library.FilesGeneration ) continue;
					if ( !gpuDrivenModes.TryGetValue( mode, out checkedMode ) )
						gpuDrivenModes.Add( mode, checkedMode = new( source, generation ) );
					else if ( checkedMode.Generation != generation )
					{
						if ( checkedMode.Source == source )
							Volatile.Write( ref checkedMode.Generation, generation );
						else
						{
							retired = ReplacePulledSource( checkedMode, source );
							gpuDrivenModes.Add( mode, checkedMode = new( source, generation ) );
						}
					}
				}

				if ( retired is not null && RetireVariant is { } retire )
					foreach ( var prior in retired ) retire( prior );
			}

			if ( Volatile.Read( ref gpuDrivenVariants ).TryGetValue( key, out known ) && ReferenceEquals( known.Mode, checkedMode ) )
				return known.Variant;

			ShaderVariant variant = null;
			if ( checkedMode.Source.Form is not null )
			{
				// Made outside the lock, as Variant's are; two-sided as they are.
				var asked = new AskedAttributes( inputs, attributes );
				try
				{
					variant = library.Variant( shader, mode, features, combos, attributes is null ? null : asked.Lookup, gpuDriven: true, out pending );
					if ( twoSided ) variant = variant?.TwoSided;
					if ( pending ) return variant;
				}
				catch ( System.IO.InvalidDataException )
				{
					pending = false;
					variant = null;
				}

				if ( Widen( inputs, asked.Missing ) ) return variant;
			}

			lock ( variantsGate )
			{
				if ( loaded != loads || generation != library.FilesGeneration || !ReferenceEquals( gpuDrivenModes.GetValueOrDefault( mode ), checkedMode ) ) return variant;
				if ( gpuDrivenVariants.TryGetValue( key, out known ) ) return known.Variant;
				Volatile.Write( ref gpuDrivenVariants, new Dictionary<string, PulledVariant>( gpuDrivenVariants ) { [key] = new( variant, checkedMode ) } );
				return variant;
			}
		}
	}

	bool Feature( string name ) => Shader?.FeatureIndex( name ) is int index && index >= 0 && Features[index] != 0;

	/// <summary>A feature that's set and selects code in its shader (<see cref="ShaderFile.FeatureSelectsCode"/>).</summary>
	bool FeatureInUse( string name ) => Feature( name ) && Shader.FeatureSelectsCode( Shader.FeatureIndex( name ) );

	public override string Name { get; }
	/// <summary>
	/// Whether it blends: its translucency features, or the <c>translucent</c> attribute its shader exports, as native reads a
	/// material's (a shader that defines <c>S_TRANSLUCENT</c> itself, as Rubble's glass does, exports it from sbox_pixel.fxc
	/// with no feature). A translucency feature its shader only declares and never reads (blendable.shader's
	/// <c>F_ADDITIVE_BLEND</c>, from sbox/common_features.slangh) doesn't count: a value left in the material by another shader
	/// draws nothing differently on native. Worked out once per load: draws ask for every draw.
	/// </summary>
	public override bool IsTranslucent
	{
		get
		{
			// The load it was worked out for, and the answer in the low bits (0 not yet, 1 no, 2 yes)
			var known = Volatile.Read( ref translucent );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (FeatureInUse( "F_TRANSLUCENT" ) || FeatureInUse( "F_ADDITIVE_BLEND" ) || Attribute( "translucent", false ) ? 2L : 1L);
				Volatile.Write( ref translucent, known );
			}

			return (known & 3) == 2;
		}
	}

	long translucent;

	/// <summary>
	/// Whether its pixel shader clips: its alpha test feature, or the <c>alphatest</c> attribute its shader exports, as native
	/// reads a material's (a shader that defines <c>S_ALPHA_TEST</c> itself, as fur and Sandblocks' voxels do, exports it from
	/// sbox_pixel.fxc with no feature). Its depth draws then keep the pixel shader, so the prepass doesn't write depth where
	/// colour clips (a colour pass that tests depth EQUAL against it draws nothing behind those texels). Worked out once per
	/// load, as <see cref="IsTranslucent"/>.
	/// </summary>
	public override bool IsAlphaTest
	{
		get
		{
			var known = Volatile.Read( ref alphaTest );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (Feature( "F_ALPHA_TEST" ) || Attribute( "alphatest", false ) ? 2L : 1L);
				Volatile.Write( ref alphaTest, known );
			}

			return (known & 3) == 2;
		}
	}

	long alphaTest;
	public override bool ReadsFrameBuffer => false;

	/// <summary>
	/// Whether its depth draws with the shared depth-only material: only a shader that says its vertices are plain with
	/// <c>BoolAttribute( ShadowFastPath, true )</c> (complex, simple and the other standard shaders), as native's. Any other
	/// shader's depth comes from its own depth program, which moves its vertices as its colour pass does: a colour pass that
	/// tests depth EQUAL against the prepass (Sandblocks' voxels) matches it only then. A two-sided one takes the depth-only
	/// material's copy that draws both faces. Worked out once per load.
	/// </summary>
	public override bool ShadowFastPath
	{
		get
		{
			if ( Shader is null || IsTranslucent || IsAlphaTest ) return false;
			var known = Volatile.Read( ref fastPath );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (Attribute( "ShadowFastPath", false ) ? 2L : 1L);
				Volatile.Write( ref fastPath, known );
			}

			return (known & 3) == 2;
		}
	}

	long fastPath;

	/// <summary>
	/// Whether its shader declares its vertices animate, <c>BoolAttribute( AnimatesVertices, true )</c> (under a feature, as
	/// <c>#if F_FOLIAGE_ANIMATION</c>, for the material's features), or the compiled material sets it. Worked out once per load.
	/// </summary>
	public override bool? AnimatesVertices
	{
		get
		{
			if ( Shader is null ) return false;
			var known = Volatile.Read( ref animatesVertices );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (Attribute( "AnimatesVertices", false ) ? 2L : 1L);
				Volatile.Write( ref animatesVertices, known );
			}

			return (known & 3) == 2;
		}
	}

	long animatesVertices;

	/// <summary>
	/// Whether its shader declares <c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c>: an effect that reads the sun's shadows
	/// away from the depth's surfaces (<see cref="ShaderDeclarations.ReadsSunShadows"/>: a compiled shader's combos in any mode,
	/// or a module-only shader's module), unless the compiled material sets it.
	/// </summary>
	internal override bool ReadsSunShadowsOffSurfaces
		=> File?.IntAttributes is { } own && own.TryGetValue( ShaderDeclarations.ReadsSunShadowsOffSurfaces, out var set ) ? set != 0 : ShaderDeclarations.ReadsSunShadows( Shader );

	public override bool NeedsLightProbe
	{
		get
		{
			// Worked out once (0 until then, 1 no, 2 yes), as the draw loop asks for every draw
			var known = Volatile.Read( ref needsLightProbe );
			if ( known == 0 ) Volatile.Write( ref needsLightProbe, known = Attribute( "NeedsLightProbe", true ) && Attribute( "UsesBakedLightingFromProbe", true ) ? 2 : 1 );
			return known == 2;
		}
	}

	int needsLightProbe;

	/// <summary>
	/// A material that names a shader alias (<c>complex</c>, <c>simple</c>) and doesn't set <c>NeedsLightProbe</c> itself,
	/// drawn as a shader that needs a probe: the engine's flags miss it (<see cref="GpuMaterial.NeedsUnflaggedLightProbe"/>).
	/// </summary>
	internal override bool NeedsUnflaggedLightProbe => ProbeAttributeFromAlias( File ) && NeedsLightProbe;

	/// <summary>
	/// Whether the engine reads <c>NeedsLightProbe</c> for a compiled material from an alias's compiled shader: the material
	/// names a shader alias (<see cref="ShaderAliases"/>) and doesn't set the attribute itself.
	/// </summary>
	internal static bool ProbeAttributeFromAlias( MaterialFile file )
	{
		if ( file is not { Shader: { Length: > 0 } named } || file.IntAttributes?.ContainsKey( "NeedsLightProbe" ) == true ) return false;
		var path = SurfaceShaders.ShaderPath( named );
		return !string.Equals( ShaderAliases.Resolve( path ), path, StringComparison.Ordinal );
	}

	/// <summary>
	/// A bool attribute of the material as native's <c>GetBoolAttributeOrDefault</c> reads it: the compiled material's,
	/// else what its shader's forward static combos export (<c>BoolAttribute( NeedsLightProbe, ... )</c>).
	/// </summary>
	internal bool Attribute( string name, bool fallback )
	{
		if ( File?.IntAttributes is { } own && own.TryGetValue( name, out var set ) ) return set != 0;
		if ( Shader is not { } shader || (shader.Mode( "Forward" ) ?? shader.Mode( "VrForward" )) is not { } mode ) return fallback;

		foreach ( var type in (ReadOnlySpan<ShaderProgramType>)[ShaderProgramType.Features, ShaderProgramType.Vertex, ShaderProgramType.Pixel] )
		{
			if ( shader[type] is not { } program ) continue;
			var id = shader.StaticComboId( program, mode, Features );
			if ( !program.HasCombo( id ) ) continue;

			StaticCombo combo;
			try
			{
				combo = program.LoadCombo( id );
			}
			catch ( System.IO.InvalidDataException )
			{
				continue;
			}

			foreach ( var attribute in combo.Attributes )
			{
				if ( attribute.Value is bool value && string.Equals( attribute.Name, name, StringComparison.OrdinalIgnoreCase ) ) return value;
			}
		}

		return fallback;
	}

	/// <summary>A material's bool attribute: a surface answers as the material it stands in for.</summary>
	internal static bool BoolAttribute( GpuMaterial material, string name, bool fallback = false ) => material switch
	{
		BackendMaterial m => m.Attribute( name, fallback ),
		SurfaceMaterial s => s.Attribute( name, fallback ),
		_ => fallback,
	};

	public override ulong SimilarityKey => (ulong)(Shader?.Name.GetHashCode() ?? 0);

	/// <summary>Drop its material objects and their sets. It still draws if it's used again (shared materials are).</summary>
	public override void Dispose() => Disposing?.Invoke( this );

	/// <summary>Called when it's disposed, so the device can drop what it made for it.</summary>
	internal Action<BackendMaterial> Disposing;
}

/// <summary>
/// One vertex of a <see cref="BackendMesh"/>: position, normal, uv and tangent (u direction and v sign); the tangent is
/// worked out from the uvs when it's left zero.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
public struct MeshVertex( Vector3 position, Vector3 normal, Vector2 uv )
{
	/// <summary>Position in the mesh's space.</summary>
	public Vector3 Position = position;

	/// <summary>Unit normal.</summary>
	public Vector3 Normal = normal;

	/// <summary>Texture coordinates.</summary>
	public Vector2 Uv = uv;

	/// <summary>Tangent along u, and the sign of v's direction relative to normal x tangent.</summary>
	public Vector4 Tangent;
}

/// <summary>
/// Geometry from raw vertex and index data, in a vertex and an index buffer on the GPU.
/// </summary>
public sealed class BackendMesh : GpuMesh, IBackendGeometry
{
	internal BufferHandle Vertices { get; }
	internal BufferHandle Indices { get; }
	internal IndexFormat IndexFormat { get; }

	readonly string name;
	readonly DrawGeometry geometry;

	/// <summary>Position, normal, uv and tangent, as <see cref="MeshVertex"/> lays them out.</summary>
	internal static readonly VertexLayout Layout = new( Marshal.SizeOf<MeshVertex>(),
	[
		new( VertexSemantic.Position, 0, VertexFormat.Float3, 0 ),
		new( VertexSemantic.Normal, 0, VertexFormat.Float3, 12 ),
		new( VertexSemantic.TexCoord, 0, VertexFormat.Float2, 24 ),
		new( VertexSemantic.TexCoord, 1, VertexFormat.Float2, 24 ),
		new( VertexSemantic.Tangent, 0, VertexFormat.Float4, 32 ),
	] );

	BackendMesh( BufferHandle vertices, BufferHandle indices, IndexFormat format, string name, PooledGeometry? pooled, VertexLayout layout = null )
	{
		Vertices = vertices;
		Indices = indices;
		IndexFormat = format;
		this.name = name;
		geometry = new DrawGeometry( vertices, 0, indices, 0, format, 0, layout ?? Layout, UncompressedTangentFrame: true, pooled );
	}

	DrawGeometry IBackendGeometry.For( int mesh, int drawCall ) => geometry;

	/// <inheritdoc/>
	public override string Name => name;

	/// <summary>
	/// A one-draw mesh of triangles from vertices and 32-bit indices, drawn with <paramref name="material"/>.
	/// Tangents left zero are computed from the uvs. Without <paramref name="pooled"/> it stays out of the GPU-driven pages:
	/// the device's own meshes (the sky box, the full-screen quad) last as long as it and would hold a page each.
	/// </summary>
	public static RenderMesh Create( BackendDevice device, ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices, GpuMaterial material, string name, bool pooled = true )
	{
		ArgumentOutOfRangeException.ThrowIfZero( vertices.Length );
		ArgumentOutOfRangeException.ThrowIfZero( indices.Length );

		var data = vertices.ToArray();
		ComputeTangents( data, indices );

		var gpu = device.Gpu;
		var vertexBuffer = gpu.CreateBuffer( new BufferInfo { Size = data.Length * (long)Marshal.SizeOf<MeshVertex>(), Usage = BufferUsage.Vertex, Name = $"{name} vertices" } );
		var indexBuffer = gpu.CreateBuffer( new BufferInfo { Size = indices.Length * 4L, Usage = BufferUsage.Index, Name = $"{name} indices" } );
		gpu.WriteBuffer<MeshVertex>( vertexBuffer, data );
		gpu.WriteBuffer( indexBuffer, indices );

		var mins = data[0].Position;
		var maxs = data[0].Position;
		foreach ( var v in data )
		{
			mins = Vector3.Min( mins, v.Position );
			maxs = Vector3.Max( maxs, v.Position );
		}

		// In the GPU-driven pages too, when the device keeps them
		PooledGeometry? inPages = null;
		if ( pooled && device.GpuDrivenTables is { } tables && tables.FitsVertexPage( data.Length * (long)Marshal.SizeOf<MeshVertex>() )
			&& tables.FitsVertexPage( data.Length * (long)BackendModel.PositionStride ) && tables.FitsIndexPage( indices.Length * (long)sizeof( uint ) ) )
		{
			var (slot, offset) = tables.AddVertices( MemoryMarshal.AsBytes( data.AsSpan() ) );
			var (page, pageSlot, first) = tables.AddIndices( MemoryMarshal.AsBytes( indices ), IndexFormat.UInt32 );
			var geometryRecord = tables.Geometry( slot, offset, device.Layout( Layout ), data.Length );
			if ( geometryRecord != 0 )
			{
				// Positions alone for depth-only draws.
				var positions = new float[data.Length * 3];
				for ( int i = 0; i < data.Length; i++ )
				{
					positions[i * 3] = data[i].Position.x;
					positions[i * 3 + 1] = data[i].Position.y;
					positions[i * 3 + 2] = data[i].Position.z;
				}

				var (_, positionOffset, positionSlot) = tables.AddVertexStream( MemoryMarshal.AsBytes( positions.AsSpan() ) );
				var positionsRecord = tables.Geometry( positionSlot, positionOffset, device.Layout( BackendModel.PositionLayout ), data.Length );
				inPages = new PooledGeometry( geometryRecord, page, pageSlot, first, IndexFormat.UInt32, positionsRecord, data.Length );
			}
			else
			{
				tables.ReleaseRange( slot, data.Length * Marshal.SizeOf<MeshVertex>() );
				tables.ReleaseRange( pageSlot, indices.Length * sizeof( uint ) );
			}
		}

		var geometry = new BackendMesh( vertexBuffer, indexBuffer, IndexFormat.UInt32, name, inPages );
		var draw = new RenderMesh.Draw( 0, 0, 0, indices.Length, data.Length, 0, material );
		return new RenderMesh( geometry, new BBox( mins, maxs ), [[draw]] );
	}

	/// <summary>
	/// A one-draw mesh of triangles from vertices of a layout of their own (<paramref name="layout"/>: uncompressed normals
	/// and tangents, streams a shader reads by semantic) and 32-bit indices, drawn with <paramref name="material"/> within
	/// <paramref name="bounds"/>: a mesh made in code that <see cref="MeshVertex"/> can't describe, such as a water body's
	/// clipmap. It isn't kept in the GPU-driven pages.
	/// </summary>
	internal static RenderMesh Create<T>( BackendDevice device, ReadOnlySpan<T> vertices, VertexLayout layout, ReadOnlySpan<uint> indices, BBox bounds, GpuMaterial material, string name ) where T : unmanaged
	{
		ArgumentOutOfRangeException.ThrowIfZero( vertices.Length );
		ArgumentOutOfRangeException.ThrowIfZero( indices.Length );

		var gpu = device.Gpu;
		var vertexBuffer = gpu.CreateBuffer( new BufferInfo { Size = vertices.Length * (long)Marshal.SizeOf<T>(), Usage = BufferUsage.Vertex, Name = $"{name} vertices" } );
		var indexBuffer = gpu.CreateBuffer( new BufferInfo { Size = indices.Length * 4L, Usage = BufferUsage.Index, Name = $"{name} indices" } );
		gpu.WriteBuffer( vertexBuffer, vertices );
		gpu.WriteBuffer( indexBuffer, indices );

		var geometry = new BackendMesh( vertexBuffer, indexBuffer, IndexFormat.UInt32, name, null, layout );
		var draw = new RenderMesh.Draw( 0, 0, 0, indices.Length, vertices.Length, 0, material );
		return new RenderMesh( geometry, bounds, [[draw]] );
	}

	/// <summary>
	/// Per-vertex tangents from each triangle's uv derivatives, for vertices whose tangent is zero.
	/// </summary>
	static void ComputeTangents( MeshVertex[] vertices, ReadOnlySpan<uint> indices )
	{
		var tangents = new Vector3[vertices.Length];
		var bitangents = new Vector3[vertices.Length];
		for ( int i = 0; i + 2 < indices.Length; i += 3 )
		{
			var (a, b, c) = ((int)indices[i], (int)indices[i + 1], (int)indices[i + 2]);
			var e1 = vertices[b].Position - vertices[a].Position;
			var e2 = vertices[c].Position - vertices[a].Position;
			var d1 = vertices[b].Uv - vertices[a].Uv;
			var d2 = vertices[c].Uv - vertices[a].Uv;
			var det = d1.x * d2.y - d2.x * d1.y;
			if ( MathF.Abs( det ) < 1e-12f ) continue;
			var r = 1 / det;
			var t = (e1 * d2.y - e2 * d1.y) * r;
			var bt = (e2 * d1.x - e1 * d2.x) * r;
			foreach ( var v in (ReadOnlySpan<int>)[a, b, c] )
			{
				tangents[v] += t;
				bitangents[v] += bt;
			}
		}

		for ( int i = 0; i < vertices.Length; i++ )
		{
			ref var v = ref vertices[i];
			if ( v.Tangent != default ) continue;

			var n = v.Normal;
			var t = tangents[i] - n * Vector3.Dot( n, tangents[i] );
			if ( t.LengthSquared < 1e-12f ) t = MathF.Abs( n.z ) < 0.9f ? Vector3.Cross( Vector3.Up, n ) : Vector3.Cross( Vector3.Forward, n );
			t = t.Normal;
			var sign = Vector3.Dot( Vector3.Cross( n, t ), bitangents[i] ) < 0 ? -1f : 1f;
			v.Tangent = new Vector4( t.x, t.y, t.z, sign );
		}
	}
}
