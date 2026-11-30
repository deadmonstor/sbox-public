namespace Borealis;

/// <summary>
/// Named values and combos shaders read: per frame, per pass, per object. Made by the <see cref="GpuDevice"/>.
/// </summary>
public abstract class ShaderParameters
{
	/// <summary>Set an integer.</summary>
	public abstract void Set( StringToken name, int value );

	/// <summary>Set an unsigned integer.</summary>
	public abstract void Set( StringToken name, uint value );

	/// <summary>Set a float.</summary>
	public abstract void Set( StringToken name, float value );

	/// <summary>Set a bool.</summary>
	public abstract void Set( StringToken name, bool value );

	/// <summary>Set a 2D vector.</summary>
	public abstract void Set( StringToken name, Vector2 value );

	/// <summary>Set a 3D vector.</summary>
	public abstract void Set( StringToken name, Vector3 value );

	/// <summary>Set a 4D vector.</summary>
	public abstract void Set( StringToken name, Vector4 value );

	/// <summary>Set a 2D integer vector.</summary>
	public abstract void Set( StringToken name, Vector2Int value );

	/// <summary>Set a matrix.</summary>
	public abstract void Set( StringToken name, Matrix value );

	/// <summary>Set a texture, or one of its mips.</summary>
	public abstract void Set( StringToken name, GpuTexture value, int mip = -1 );

	/// <summary>Set a buffer.</summary>
	public abstract void Set( StringToken name, GpuBuffer value );

	/// <summary>Set a shader combo.</summary>
	public abstract void SetCombo( StringToken name, int value );

	/// <summary>Set a struct of shader constants.</summary>
	public abstract void SetData<T>( StringToken name, in T value ) where T : unmanaged;

	/// <summary>Set a constant buffer's bytes, as the engine's <c>RenderAttributes.SetData</c> keeps them.</summary>
	public abstract void SetData( StringToken name, ReadOnlySpan<byte> data );

	/// <summary>Set a shader combo on or off.</summary>
	public void SetCombo( StringToken name, bool value ) => SetCombo( name, value ? 1 : 0 );

	/// <summary>A bool, or <paramref name="fallback"/> if it isn't set.</summary>
	public abstract bool GetBool( StringToken name, bool fallback = false );

	/// <summary>Copy every value into <paramref name="target"/>, overwriting what it has.</summary>
	public abstract void MergeTo( ShaderParameters target );

	/// <summary>Remove every value.</summary>
	public abstract void Clear();

	/// <summary>A stable, equivalent binding state for batching, or this instance when the backend cannot snapshot it.</summary>
	internal virtual ShaderParameters CanonicalForBatching() => this;

	static int residentBindingRevision;
	internal static int ResidentBindingRevision => System.Threading.Volatile.Read( ref residentBindingRevision );
	internal static void ResidentBindingsChanged() => System.Threading.Interlocked.Increment( ref residentBindingRevision );

	/// <summary>Whether this set needs object-specific bindings. Backends accepting empty sets must report in-place changes.</summary>
	internal virtual bool WatchResidentBindings() => true;

	/// <summary>
	/// Remove every value from a set nothing reads any more (<see cref="ParameterPool"/>'s), keeping what held them to hold
	/// the next ones.
	/// </summary>
	internal virtual void Recycle() => Clear();
}
