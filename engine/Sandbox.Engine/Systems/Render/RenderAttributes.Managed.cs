using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

public partial class RenderAttributes
{
	/// <summary>
	/// The values of an attribute set kept in managed code, for a backend that isn't Source 2's
	/// (<see cref="RenderBackend.BeginBlock"/>). Null for a native set, which is every set on Source 2.
	/// </summary>
	internal ManagedRenderAttributes Managed { get; private set; }

	/// <summary>
	/// Whether this set keeps its values in managed code rather than in a native <c>CRenderAttributes</c>.
	/// </summary>
	internal bool IsManaged => Managed is not null;

	/// <summary>
	/// A managed copy of a native set's values, kept when the process draws on a backend that lowers attributes itself
	/// (<see cref="KeepManagedCopy"/>): a scene object's, which a custom object merges into the
	/// attributes it draws with and a model's draws read as its object attributes. Null otherwise, and always for a set that is <see cref="Managed"/>.
	/// </summary>
	internal ManagedRenderAttributes Shadow { get; private set; }

	/// <summary>
	/// Keep a managed copy of what's set on this native set from now on (<see cref="Shadow"/>), so it merges into managed sets.
	/// </summary>
	internal void KeepManagedCopy()
	{
		if ( Managed is null ) Shadow ??= new ManagedRenderAttributes();
	}

	/// <summary>
	/// <see cref="Shadow"/> as an attribute set of its own, to draw with on a backend that lowers attributes itself (a dynamic
	/// object's on Borealis.Gpu). Null without a managed copy.
	/// </summary>
	internal RenderAttributes ShadowSet => Shadow is null ? null : shadowSet ??= new RenderAttributes( Shadow );

	/// <summary>The values a backend that lowers attributes itself reads: a managed set's own, or a native set's copy. Null for a native set without one.</summary>
	internal ManagedRenderAttributes ManagedValues => Managed ?? Shadow;

	/// <summary>Whether nothing is set: the managed values where there are any (on Borealis.Gpu there's no native set), else the native set's.</summary>
	internal bool IsEmpty => ManagedValues is { } values ? values.IsEmpty : !attributes.IsValid || attributes.IsEmpty();

	/// <summary>This set if it's managed, else <see cref="ShadowSet"/>: the set to draw with on a backend that lowers attributes itself.</summary>
	internal RenderAttributes ManagedSet => Managed is not null ? this : ShadowSet;

	RenderAttributes shadowSet;

	RenderAttributes( ManagedRenderAttributes managed )
	{
		Managed = managed;
	}

	/// <summary>
	/// An attribute set with no native side: what a render block on a backend other than Source 2's holds.
	/// </summary>
	internal static RenderAttributes CreateManaged() => new( new ManagedRenderAttributes() );

	/// <summary>
	/// A constant buffer's bytes as <see cref="SetData{T}(in StringToken, T[])"/> sets them, without the copy on a managed set:
	/// the caller keeps <paramref name="data"/> unchanged while the set is drawn with (a Borealis.Gpu frame's view constants,
	/// which live as long as its block). A native set takes a copy as usual.
	/// </summary>
	internal void SetDataShared( in StringToken k, byte[] data )
	{
		if ( Managed is not null ) Managed.SetShared( k, data );
		else SetData( k, data );
	}

	/// <summary>
	/// An attribute set for the device being recorded for: managed, so a recording (a post process's command list) can draw
	/// with it.
	/// </summary>
	internal static RenderAttributes ForRecording() => CreateManaged();
}

/// <summary>
/// Render attribute values by token: a backend's numeric inputs as float arrays (a matrix as 16, in memory order),
/// exact integral scalars for managed reads, textures with a mip, buffers, samplers, constant buffer bytes, and combos.
/// Setting a value again reuses its array (and a cleared value's), so a set filled every frame allocates nothing in
/// steady state: readers read the values they're handed before they're set again, and keep none.
/// </summary>
internal sealed class ManagedRenderAttributes
{
	// Exact type checks: a pattern over arrays goes through a cast helper per value, as an array of another element type may convert
	static bool IsFloats( object value ) => value is not null && value.GetType() == typeof( float[] );
	static bool IsBytes( object value ) => value is not null && value.GetType() == typeof( byte[] );

	internal Action<uint?> ClassificationChanged;

	/// <summary>A texture and the mip bound (-1 for all).</summary>
	public readonly record struct TextureValue( Texture Texture, int Mip );

	/// <summary>A value or combo, the <see cref="Version"/> it was last set at, and the refill it was last set in (<see cref="BeginRefill"/>).</summary>
	public struct Entry<T>
	{
		public T Value;
		public int Stamp;
		// Only scalar integer attributes carry exact bits. Value is still the float array used by existing shader lowering.
		public uint? IntegerBits;
		public int Refill;
		internal bool CameraGlobal;
		internal int HashedStamp;
		internal uint EntryHash;
	}

	/// <summary>The values and combos, and what reuses their arrays.</summary>
	sealed class Store
	{
		public readonly Dictionary<uint, Entry<object>> Values = new();
		public readonly Dictionary<uint, Entry<int>> Combos = new();

		// Arrays that cleared or replaced values left, by token, reused when the token is set again. Not texture boxes: they're
		// shared per texture (WholeTextures, MipValue), and one kept here would hold its texture past the set's clear
		public readonly Dictionary<uint, object> Spare = new();

		// Constant buffer bytes set without a copy (SetShared): the caller's, never written or reused here
		public readonly HashSet<uint> Borrowed = new();
		public Dictionary<uint, (Entry<object> Entry, bool Borrowed)> DisplacedValues;
		public Dictionary<uint, Entry<int>> DisplacedCombos;

		public int Version, RemovedAt;
		public long ValueFingerprint;
		public int FingerprintVersion = int.MinValue;
		public int MergeSource, MergeSourceVersion, MergeTargetVersion;
		public bool MergeCameraGlobals;

		// The refill under way (BeginRefill), how many values and combos it hasn't set again yet, and the keys a sweep found not
		// set again, reused
		public int Refill, Untouched;
		public bool Refilling;
		public readonly List<uint> Unset = new();

		/// <summary>
		/// Become a copy of <paramref name="other"/>: its numbers and copied bytes into arrays of this store's own (reused by token,
		/// so a set copied every frame allocates nothing once warm), what's shared (boxes, buffers, borrowed bytes) as it is.
		/// </summary>
		public void CopyFrom( Store other )
		{
			foreach ( var (k, entry) in Values ) Keep( k, entry.Value );
			Values.Clear();
			Borrowed.Clear();
			foreach ( var (k, entry) in other.Values )
			{
				var value = entry.Value;
				if ( IsFloats( value ) ) value = Copy( k, Unsafe.As<float[]>( value ) );
				else if ( IsBytes( value ) )
				{
					if ( !other.Borrowed.Contains( k ) ) value = Copy( k, Unsafe.As<byte[]>( value ) );
					else Borrowed.Add( k );
				}
				Values[k] = entry with { Value = value };
			}

			Combos.Clear();
			foreach ( var (k, entry) in other.Combos ) Combos[k] = entry;
			DisplacedValues?.Clear();
			if ( other.DisplacedValues is { Count: > 0 } locals )
				foreach ( var (k, local) in locals ) (DisplacedValues ??= new()).Add( k, local );
			DisplacedCombos?.Clear();
			if ( other.DisplacedCombos is { Count: > 0 } combos )
				foreach ( var (k, local) in combos ) (DisplacedCombos ??= new()).Add( k, local );
			Version = other.Version;
			RemovedAt = other.RemovedAt;
			(MergeSource, MergeSourceVersion, MergeTargetVersion, MergeCameraGlobals) = (other.MergeSource, other.MergeSourceVersion, other.MergeTargetVersion, other.MergeCameraGlobals);
			(Refill, Refilling, Untouched) = (other.Refill, other.Refilling, other.Untouched);
		}

		public T[] Copy<T>( uint k, T[] source )
		{
			var array = Array<T>( k, source.Length );
			source.AsSpan().CopyTo( array );

			// The struct a constant buffer's bytes hold goes with them (BindingChecks), in development builds
			if ( typeof( T ) == typeof( byte ) && Borealis.Backend.ShaderDrawer.CheckBindingsByDefault ) Borealis.Backend.BindingChecks.CopyDescription( Unsafe.As<byte[]>( source ), Unsafe.As<byte[]>( array ) );
			return array;
		}

		// An array of this length for k's value that only this store holds: its value's, else one a cleared value left, else new
		public T[] Array<T>( uint k, int length )
		{
			if ( Values.TryGetValue( k, out var current ) && current.Value is { } value && value.GetType() == typeof( T[] ) && Unsafe.As<T[]>( value ) is var array && array.Length == length && Owns( k, array ) ) return array;
			if ( Spare.Remove( k, out var old ) && old.GetType() == typeof( T[] ) && Unsafe.As<T[]>( old ) is var kept && kept.Length == length ) return kept;
			return length == 0 ? [] : new T[length];
		}

		public void Put( uint k, object value, int stamp, uint? integerBits = null, bool cameraGlobal = false )
		{
			if ( !cameraGlobal ) DisplacedValues?.Remove( k );
			ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault( Values, k, out var existed );
			if ( existed && !ReferenceEquals( entry.Value, value ) ) Keep( k, entry.Value );
			if ( existed ) Touch( ref entry.Refill );
			entry.Value = value;
			entry.Stamp = stamp;
			entry.IntegerBits = integerBits;
			entry.Refill = Refill;
			entry.CameraGlobal = cameraGlobal;
		}

		public void PutCombo( uint k, int value, int stamp, bool cameraGlobal = false )
		{
			if ( !cameraGlobal ) DisplacedCombos?.Remove( k );
			ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault( Combos, k, out var existed );
			if ( existed ) Touch( ref entry.Refill );
			entry = new Entry<int> { Value = value, Stamp = stamp, Refill = Refill, CameraGlobal = cameraGlobal };
		}

		/// <summary>A value set again as it was: in a refill, it stays.</summary>
		public void Again( uint k )
		{
			ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef( Values, k );
			DisplacedValues?.Remove( k );
			entry.CameraGlobal = false;
			if ( Refilling ) Touch( ref entry.Refill );
		}

		public void ComboAgain( uint k )
		{
			ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef( Combos, k );
			DisplacedCombos?.Remove( k );
			entry.CameraGlobal = false;
			if ( Refilling ) Touch( ref entry.Refill );
		}

		// An entry the refill reached: one it hadn't yet is no longer waiting to be set again
		public void Touch( ref int refill )
		{
			if ( !Refilling || refill == Refill ) return;
			refill = Refill;
			Untouched--;
		}

		/// <summary>Remove what the refill hasn't set again, so what's read is only what was set since it began.</summary>
		public void Sweep()
		{
			var unset = Unset;
			foreach ( var (k, entry) in Values )
			{
				if ( entry.Refill != Refill ) unset.Add( k );
			}

			var removed = unset.Count > 0;
			foreach ( var k in unset )
			{
				DisplacedValues?.Remove( k );
				Values.Remove( k, out var old );
				Keep( k, old.Value );
				Own( k );
			}

			unset.Clear();
			foreach ( var (k, entry) in Combos )
			{
				if ( entry.Refill != Refill ) unset.Add( k );
			}

			removed |= unset.Count > 0;
			foreach ( var k in unset )
			{
				DisplacedCombos?.Remove( k );
				Combos.Remove( k );
			}
			unset.Clear();
			Untouched = 0;
			if ( removed ) RemovedAt = ++Version;
		}

		// An array this store made (numbers', copied bytes') waits to be reused for its token
		public void Keep( uint k, object old )
		{
			if ( IsFloats( old ) || (IsBytes( old ) && !Borrowed.Contains( k )) ) Spare[k] = old;
		}

		bool Owns( uint k, object value ) => !IsBytes( value ) || !Borrowed.Contains( k );

		public void Own( uint k )
		{
			if ( Borrowed.Count > 0 ) Borrowed.Remove( k );
		}

		public void SaveLocalValue( uint k, Entry<object> entry )
		{
			var value = entry.Value;
			bool borrowed = Borrowed.Contains( k );
			// Saved owned bytes are immutable; both render epochs can share them until restored into a writable array.
			if ( IsFloats( value ) ) value = ((float[])value).Clone();
			else if ( IsBytes( value ) && !borrowed )
			{
				var copy = (byte[])((byte[])value).Clone();
				if ( Borealis.Backend.ShaderDrawer.CheckBindingsByDefault ) Borealis.Backend.BindingChecks.CopyDescription( (byte[])value, copy );
				value = copy;
			}
			(DisplacedValues ??= new())[k] = (entry with { Value = value }, borrowed);
		}

		public void RestoreLocalValue( uint k )
		{
			if ( DisplacedValues?.Remove( k, out var saved ) != true ) return;
			var value = saved.Entry.Value;
			if ( IsFloats( value ) ) value = Copy( k, (float[])value );
			else if ( IsBytes( value ) && !saved.Borrowed ) value = Copy( k, (byte[])value );
			Put( k, value, ++Version, saved.Entry.IntegerBits );
			if ( saved.Borrowed ) Borrowed.Add( k );
		}
	}

	// What the main thread writes, and what the render thread's frame reads while the main thread writes the next one's (Writing)
	Store current = new(), held;
	long splitEpoch = -1;
	static int mergeIdentity;
	int mergeId;

	/// <summary>
	/// The store a read on this thread reads: on the render thread, the set as its frame was handed over (the held copy once the
	/// main thread has written since: <see cref="Writing"/>); anywhere else, what's written now.
	/// </summary>
	Store Reading
	{
		get
		{
			var now = Volatile.Read( ref current );
			var store = !ThreadSafe.IsRenderThread || Volatile.Read( ref splitEpoch ) != Rendering.RenderSync.Epoch ? now : held;

			// Read part way through a refill: what it hasn't set again goes first
			if ( store.Untouched > 0 ) store.Sweep();
			return store;
		}
	}

	/// <summary>
	/// Whether the set is written only while no frame reads it, between the render thread's frames (a game drawing's
	/// recording, written in the extract and read by the frame it hands over): its writes never need a copy for a frame.
	/// </summary>
	internal bool BetweenFrames { get; set; }

	/// <summary>
	/// What a backend lowered this set into, kept with it to use again while its values don't change (Borealis.Gpu's lowered
	/// sets for immediate draws and dispatches). Read and written only by the thread recording with the set.
	/// </summary>
	internal object Lowered;

	/// <summary>
	/// The store a write goes into. While a frame handed over may be drawing on the render thread (<see cref="Rendering.RenderSync.Overlapping"/>),
	/// the main thread's first write since the hand-over leaves the store as it was for that frame and goes on in a copy, so the
	/// frame reads every value as it was handed over, as it reads them on the main thread before the next update writes them. A
	/// set nobody writes isn't copied, nor anything in serial mode or on the render thread.
	/// </summary>
	Store Writing()
	{
		if ( !Rendering.RenderSync.Overlapping || ThreadSafe.IsRenderThread || BetweenFrames ) return current;
		var epoch = Rendering.RenderSync.Epoch;
		if ( splitEpoch == epoch ) return current;

		// The other store isn't read in this frame: the render thread reads the one current until the split, and held after
		var old = current;
		var fresh = held ?? new Store();
		fresh.CopyFrom( old );
		held = old;
		Volatile.Write( ref splitEpoch, epoch );
		Volatile.Write( ref current, fresh );
		Rendering.RenderSync.CountAttributeSplit();
		return fresh;
	}

	/// <summary>Every value by token: <c>float[]</c>, <see cref="TextureValue"/>, <see cref="GpuBuffer"/>, <c>SamplerState</c>, <c>byte[]</c> or a string.</summary>
	public Entries<object> Values => new( Reading.Values, int.MinValue );

	/// <summary>Every combo by token.</summary>
	public Entries<int> Combos => new( Reading.Combos, int.MinValue );

	/// <summary>The values set after <see cref="Version"/> was <paramref name="version"/>.</summary>
	public Entries<object> ValuesSince( int version ) => new( Reading.Values, version );

	/// <summary>The combos set after <see cref="Version"/> was <paramref name="version"/>.</summary>
	public Entries<int> CombosSince( int version ) => new( Reading.Combos, version );

	/// <summary>Changes whenever a value or combo is set or cleared, for a reader that converts them only when they change.</summary>
	public int Version => Reading.Version;

	/// <summary>
	/// The <see cref="Version"/> at which a value or combo last went (a clear, a null object): a reader that copies only what
	/// changed (<see cref="ValuesSince"/>) copies everything again when this is past its version.
	/// </summary>
	public int RemovedAt => Reading.RemovedAt;

	public void Set( StringToken k, params ReadOnlySpan<float> value )
	{
		var store = Writing();
		// The same numbers again change nothing, so a reader that keeps what it made from the set at a version finds it still good
		if ( store.Values.TryGetValue( k.Value, out var held ) && held.IntegerBits is null && IsFloats( held.Value ) && Unsafe.As<float[]>( held.Value ).AsSpan().SequenceEqual( value ) )
		{
			store.Again( k.Value );
			return;
		}

		var array = store.Array<float>( k.Value, value.Length );
		value.CopyTo( array );
		store.Put( k.Value, array, ++store.Version );
		store.Own( k.Value );
		ClassificationChanged?.Invoke( k.Value );
	}

	public void Set( StringToken k, in Matrix value ) => Set( k, MemoryMarshal.Cast<Matrix, float>( new ReadOnlySpan<Matrix>( in value ) ) );

	public void SetInteger( StringToken k, int value ) => SetInteger( k, unchecked((uint)value), value );
	public void SetInteger( StringToken k, uint value ) => SetInteger( k, value, value );

	void SetInteger( StringToken k, uint bits, float projection )
	{
		var store = Writing();
		if ( store.Values.TryGetValue( k.Value, out var held ) && held.IntegerBits == bits && Unsafe.As<float[]>( held.Value )[0] == projection )
		{
			store.Again( k.Value );
			return;
		}

		var array = store.Array<float>( k.Value, 1 );
		array[0] = projection;
		store.Put( k.Value, array, ++store.Version, bits );
		store.Own( k.Value );
		ClassificationChanged?.Invoke( k.Value );
	}

	/// <summary>A constant buffer's bytes, copied.</summary>
	public void SetBytes( StringToken k, ReadOnlySpan<byte> data ) => SetBytes( k, data, null );

	/// <summary>
	/// A constant buffer's bytes, copied, and the struct they hold where the writer knows it (<c>SetData&lt;T&gt;</c>), which
	/// development builds check against the shader's members (<see cref="Borealis.Backend.BindingChecks"/>); untyped bytes
	/// clear what was said before.
	/// </summary>
	public void SetBytes( StringToken k, ReadOnlySpan<byte> data, Type type )
	{
		var store = Writing();
		if ( Borealis.Backend.ShaderDrawer.CheckBindingsByDefault )
		{
			SetBytesUntagged( store, k, data );
			if ( store.Values.TryGetValue( k.Value, out var written ) && IsBytes( written.Value ) ) Borealis.Backend.BindingChecks.Describe( Unsafe.As<byte[]>( written.Value ), type );
			return;
		}

		SetBytesUntagged( store, k, data );
	}

	void SetBytesUntagged( Store store, StringToken k, ReadOnlySpan<byte> data )
	{

		// The same bytes again into a copy of the set's own change nothing, as numbers
		if ( store.Values.TryGetValue( k.Value, out var held ) && IsBytes( held.Value ) && !store.Borrowed.Contains( k.Value ) && Unsafe.As<byte[]>( held.Value ).AsSpan().SequenceEqual( data ) )
		{
			store.Again( k.Value );
			return;
		}

		var array = store.Array<byte>( k.Value, data.Length );
		data.CopyTo( array );
		store.Put( k.Value, array, ++store.Version );
		store.Own( k.Value );
		ClassificationChanged?.Invoke( k.Value );
	}

	/// <summary>A constant buffer's bytes without a copy: the caller keeps them unchanged while the set is drawn with.</summary>
	public void SetShared( StringToken k, byte[] data )
	{
		var store = Writing();
		store.Put( k.Value, data, ++store.Version );
		store.Borrowed.Add( k.Value );
		ClassificationChanged?.Invoke( k.Value );
	}

	/// <summary>A texture and mip; null clears it. The same texture and mip as before keeps the value boxed then.</summary>
	public void SetTexture( StringToken k, Texture texture, int mip )
	{
		if ( texture is null )
		{
			SetObject( k, null );
			return;
		}

		var store = Writing();
		var value = new TextureValue( texture, mip );
		if ( store.Values.TryGetValue( k.Value, out var current ) && current.Value is TextureValue now && now == value )
		{
			store.Again( k.Value );
			return;
		}

		var boxed = mip < 0 ? WholeTextures.GetValue( texture, static t => new TextureValue( t, -1 ) ) : MipValue( texture, mip );

		store.Put( k.Value, boxed, ++store.Version );
		store.Own( k.Value );
		ClassificationChanged?.Invoke( k.Value );
	}

	// Each texture's whole-texture value boxed once and shared by every set (boxes aren't changed), so a set that is new or was
	// cleared (a pooled command list's) boxes nothing for it
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture, object> WholeTextures = new();

	// And each of its mips' values, for passes that bind a mip of textures they swap between every frame (history targets)
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture, object[]> MipTextures = new();

	static object MipValue( Texture texture, int mip )
	{
		if ( mip >= 32 ) return new TextureValue( texture, mip );

		var mips = MipTextures.GetValue( texture, static _ => new object[32] );
		return System.Threading.Volatile.Read( ref mips[mip] ) ?? System.Threading.Interlocked.CompareExchange( ref mips[mip], new TextureValue( texture, mip ), null ) ?? mips[mip];
	}

	public void SetObject( StringToken k, object value )
	{
		var store = Writing();
		// The same object again (not an array or bytes, which their owner may have changed in place) changes nothing
		if ( value is not null and not Array && store.Values.TryGetValue( k.Value, out var held ) && ReferenceEquals( held.Value, value ) )
		{
			store.Again( k.Value );
			return;
		}

		if ( value is null )
		{
			if ( store.Values.Remove( k.Value, out var old ) )
			{
				store.DisplacedValues?.Remove( k.Value );
				store.Touch( ref old.Refill );
				store.Keep( k.Value, old.Value );
			}

			store.Own( k.Value );
			store.RemovedAt = ++store.Version;
			ClassificationChanged?.Invoke( k.Value );
			return;
		}

		store.Put( k.Value, value, ++store.Version );

		// Bytes from outside stay the caller's
		if ( IsBytes( value ) ) store.Borrowed.Add( k.Value );
		else store.Own( k.Value );
		ClassificationChanged?.Invoke( k.Value );
	}

	/// <summary>Whether nothing is set.</summary>
	public bool IsEmpty
	{
		get
		{
			var store = Reading;
			return store.Values.Count == 0 && store.Combos.Count == 0;
		}
	}

	/// <summary>How many values are set.</summary>
	public int ValueCount => Reading.Values.Count;

	internal (object Store, int Version) ValueIdentity
	{
		get
		{
			var store = Reading;
			return (store, store.Version);
		}
	}

	// A borrowed constant buffer can change outside the store. Don't cache equality or a hash of its bytes.
	internal bool BorrowedValues => Reading.Borrowed.Count != 0;

	internal long Fingerprint()
	{
		var store = Reading;
		if ( store.FingerprintVersion == store.Version ) return store.ValueFingerprint;
		long hash = 0;
		foreach ( var (name, entry) in store.Values )
		{
			ref var cached = ref CollectionsMarshal.GetValueRefOrNullRef( store.Values, name );
			if ( cached.HashedStamp != entry.Stamp )
			{
				var value = new HashCode();
				value.Add( name );
				value.Add( entry.IntegerBits );
				if ( IsFloats( entry.Value ) )
				{
					foreach ( var v in Unsafe.As<float[]>( entry.Value ) ) value.Add( v );
				}
				else if ( IsBytes( entry.Value ) ) value.AddBytes( Unsafe.As<byte[]>( entry.Value ) );
				else value.Add( entry.Value );
				cached.EntryHash = unchecked((uint)value.ToHashCode());
				cached.HashedStamp = entry.Stamp;
			}
			hash += cached.EntryHash;
		}
		foreach ( var (name, entry) in store.Combos ) hash += (long)HashCode.Combine( name, entry.Value, true );
		store.ValueFingerprint = hash;
		store.FingerprintVersion = store.Version;
		return hash;
	}

	/// <summary>
	/// Whether <paramref name="other"/> holds the same values and combos, as <c>CRenderAttributes::AreEqual</c> compares two
	/// sets: numbers and bytes by value, textures, buffers and samplers by what they are.
	/// </summary>
	public bool SameValues( ManagedRenderAttributes other )
	{
		if ( ReferenceEquals( this, other ) ) return true;
		if ( other is null ) return false;
		var mine = Reading;
		var theirs = other.Reading;
		if ( mine.Values.Count != theirs.Values.Count || mine.Combos.Count != theirs.Combos.Count ) return false;

		foreach ( var (k, entry) in mine.Combos )
		{
			if ( !theirs.Combos.TryGetValue( k, out var their ) || their.Value != entry.Value ) return false;
		}

		foreach ( var (k, entry) in mine.Values )
		{
			if ( !theirs.Values.TryGetValue( k, out var their ) ) return false;
			if ( entry.IntegerBits != their.IntegerBits ) return false;
			var same = IsFloats( entry.Value ) ? IsFloats( their.Value ) && Unsafe.As<float[]>( entry.Value ).AsSpan().SequenceEqual( Unsafe.As<float[]>( their.Value ) )
				: IsBytes( entry.Value ) ? IsBytes( their.Value ) && Unsafe.As<byte[]>( entry.Value ).AsSpan().SequenceEqual( Unsafe.As<byte[]>( their.Value ) )
				: Equals( entry.Value, their.Value );
			if ( !same ) return false;
		}

		return true;
	}

	public void SetCombo( StringToken k, int value )
	{
		var store = Writing();
		if ( store.Combos.TryGetValue( k.Value, out var held ) && held.Value == value )
		{
			store.ComboAgain( k.Value );
			return;
		}

		store.PutCombo( k.Value, value, ++store.Version );
	}

	public object Get( StringToken k ) => Reading.Values.TryGetValue( k.Value, out var entry ) ? entry.Value : null;
	/// <summary>Remove a combo, so it reads as unset rather than as a value.</summary>
	public void RemoveCombo( StringToken k )
	{
		var store = Writing();
		if ( !store.Combos.Remove( k.Value ) ) return;
		store.DisplacedCombos?.Remove( k.Value );
		store.RemovedAt = ++store.Version;
	}

	public int? GetCombo( StringToken k ) => Reading.Combos.TryGetValue( k.Value, out var entry ) ? entry.Value : null;

	public float[] GetFloats( StringToken k ) => Get( k ) as float[];

	public int GetInt( StringToken k, int fallback )
	{
		if ( !Reading.Values.TryGetValue( k.Value, out var entry ) ) return fallback;
		if ( entry.IntegerBits is { } bits ) return unchecked((int)bits);
		return entry.Value is float[] { Length: > 0 } f ? (int)f[0] : fallback;
	}

	public uint GetUInt( StringToken k, uint fallback )
	{
		if ( !Reading.Values.TryGetValue( k.Value, out var entry ) ) return fallback;
		if ( entry.IntegerBits is { } bits ) return bits;
		return entry.Value is float[] { Length: > 0 } f ? (uint)f[0] : fallback;
	}

	public void Clear()
	{
		var store = Writing();
		if ( store.Values.Count == 0 && store.Combos.Count == 0 ) return;
		foreach ( var (k, entry) in store.Values ) store.Keep( k, entry.Value );
		store.Values.Clear();
		store.Combos.Clear();
		store.Borrowed.Clear();
		store.DisplacedValues?.Clear();
		store.DisplacedCombos?.Clear();
		store.Untouched = 0;
		store.RemovedAt = ++store.Version;
		ClassificationChanged?.Invoke( null );
	}

	/// <summary>
	/// Start filling the set again, as a <see cref="Clear"/> and the same sets would, but keeping what's set again as it was:
	/// a value or combo set equal to what it holds doesn't move <see cref="Version"/>. What isn't set again goes before the set
	/// is next read (or at <see cref="EndRefill"/>), so a read sees only what was set since the refill began. A set filled the same way every frame (a custom object's in its run) then keeps its version, and what a
	/// reader made from it at that version (a backend's lowered set) stays good.
	/// </summary>
	public void BeginRefill()
	{
		var store = Writing();
		store.Refill++;
		store.Refilling = true;
		store.Untouched = store.Values.Count + store.Combos.Count;
	}

	/// <summary>End a refill (<see cref="BeginRefill"/>): what wasn't set since it began goes.</summary>
	public void EndRefill()
	{
		var store = Writing();
		var removedAt = store.RemovedAt;
		if ( store.Untouched > 0 ) store.Sweep();
		store.Refilling = false;
		if ( store.RemovedAt != removedAt ) ClassificationChanged?.Invoke( null );
	}

	/// <summary>Merge changed values; camera globals also remove inherited entries no longer in the source.</summary>
	public void MergeTo( ManagedRenderAttributes other, bool cameraGlobals = false )
	{
		if ( ReferenceEquals( other, this ) ) return;

		var from = Reading;
		if ( !cameraGlobals && from.Values.Count == 0 && from.Combos.Count == 0 ) return;
		var sourceId = Volatile.Read( ref mergeId );
		if ( sourceId == 0 )
		{
			Interlocked.CompareExchange( ref mergeId, Interlocked.Increment( ref mergeIdentity ), 0 );
			sourceId = Volatile.Read( ref mergeId );
		}
		var currentTarget = other.current;
		bool sameSource = currentTarget.MergeSource == sourceId && currentTarget.MergeCameraGlobals == cameraGlobals;
		if ( sameSource && !currentTarget.Refilling && currentTarget.MergeSourceVersion == from.Version && currentTarget.MergeTargetVersion == currentTarget.Version ) return;

		var to = other.Writing();
		var sourceVersion = sameSource && !to.Refilling ? to.MergeSourceVersion : int.MinValue;
		var targetVersion = sameSource && !to.Refilling && to.RemovedAt <= to.MergeTargetVersion ? to.MergeTargetVersion : int.MinValue;
		bool mayRemove = cameraGlobals && (!sameSource || from.RemovedAt > sourceVersion);
		if ( mayRemove )
		{
			bool removed = false;
			foreach ( var (k, entry) in to.Values )
				if ( entry.CameraGlobal && !from.Values.ContainsKey( k ) ) to.Unset.Add( k );
			foreach ( var k in to.Unset )
			{
				var entry = to.Values[k];
				to.Values.Remove( k );
				to.Keep( k, entry.Value );
				to.Own( k );
				var refill = entry.Refill;
				to.Touch( ref refill );
				to.RestoreLocalValue( k );
				removed = true;
			}
			to.Unset.Clear();
			foreach ( var (k, entry) in to.Combos )
				if ( entry.CameraGlobal && !from.Combos.ContainsKey( k ) ) to.Unset.Add( k );
			foreach ( var k in to.Unset )
			{
				var entry = to.Combos[k];
				to.Combos.Remove( k );
				var refill = entry.Refill;
				to.Touch( ref refill );
				if ( to.DisplacedCombos?.Remove( k, out var local ) == true ) to.PutCombo( k, local.Value, ++to.Version );
				removed = true;
			}
			to.Unset.Clear();
			if ( removed ) to.RemovedAt = ++to.Version;
		}

		int oldVersion = to.Version;
		foreach ( var (k, entry) in from.Values )
		{
			bool exists = to.Values.TryGetValue( k, out var previous );
			if ( exists && entry.Stamp <= sourceVersion && previous.Stamp <= targetVersion ) continue;
			var value = entry.Value;
			bool borrowed = from.Borrowed.Contains( k );
			if ( exists && previous.IntegerBits == entry.IntegerBits && to.Borrowed.Contains( k ) == borrowed && MergeValuesEqual( value, previous.Value, borrowed ) )
			{
				ref var existing = ref CollectionsMarshal.GetValueRefOrNullRef( to.Values, k );
				if ( !cameraGlobals ) to.Again( k );
				to.Touch( ref existing.Refill );
				continue;
			}

			if ( cameraGlobals && exists && !previous.CameraGlobal ) to.SaveLocalValue( k, previous );
			if ( IsFloats( value ) ) value = to.Copy( k, Unsafe.As<float[]>( value ) );
			else if ( IsBytes( value ) && !borrowed ) value = to.Copy( k, Unsafe.As<byte[]>( value ) );
			to.Put( k, value, ++to.Version, entry.IntegerBits, cameraGlobals );
			if ( borrowed ) to.Borrowed.Add( k );
			else to.Own( k );
		}

		foreach ( var (k, entry) in from.Combos )
		{
			if ( to.Combos.TryGetValue( k, out var previous ) && previous.Value == entry.Value )
			{
				ref var existing = ref CollectionsMarshal.GetValueRefOrNullRef( to.Combos, k );
				if ( !cameraGlobals ) to.ComboAgain( k );
				to.Touch( ref existing.Refill );
				continue;
			}
			if ( cameraGlobals && to.Combos.TryGetValue( k, out previous ) && !previous.CameraGlobal )
				(to.DisplacedCombos ??= new())[k] = previous;
			to.PutCombo( k, entry.Value, ++to.Version, cameraGlobals );
		}
		(to.MergeSource, to.MergeSourceVersion, to.MergeTargetVersion, to.MergeCameraGlobals) = (sourceId, from.Version, to.Version, cameraGlobals);
		if ( to.Version != oldVersion || mayRemove ) other.ClassificationChanged?.Invoke( null );
	}

	static bool MergeValuesEqual( object value, object previous, bool borrowed )
	{
		if ( ReferenceEquals( value, previous ) ) return true;
		if ( IsFloats( value ) ) return IsFloats( previous ) && Unsafe.As<float[]>( value ).AsSpan().SequenceEqual( Unsafe.As<float[]>( previous ) );
		if ( IsBytes( value ) ) return !borrowed && IsBytes( previous ) && Unsafe.As<byte[]>( value ).AsSpan().SequenceEqual( Unsafe.As<byte[]>( previous ) );
		return Equals( value, previous );
	}

	/// <summary>Values or combos by token, those set after a version, enumerated without allocating.</summary>
	public readonly struct Entries<T>( Dictionary<uint, Entry<T>> map, int since )
	{
		public Enumerator GetEnumerator() => new( map.GetEnumerator(), since );

		public struct Enumerator( Dictionary<uint, Entry<T>>.Enumerator inner, int since )
		{
			Dictionary<uint, Entry<T>>.Enumerator inner = inner;

			public KeyValuePair<uint, T> Current => new( inner.Current.Key, inner.Current.Value.Value );

			public uint? CurrentIntegerBits => inner.Current.Value.IntegerBits;

			public bool MoveNext()
			{
				while ( inner.MoveNext() )
				{
					if ( inner.Current.Value.Stamp > since ) return true;
				}

				return false;
			}
		}
	}
}
