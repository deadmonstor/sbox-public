using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Environment map probes: packed as native <c>EnvironmentMapConstants</c>, in native's blend order.
/// </summary>
internal sealed partial class LightBinnerFeature
{
	/// <summary>
	/// 128-byte mirror of <c>EnvironmentMapConstants</c>/<c>BinnedEnvMap</c> (lightbinner_standard.h, sbox/light_binner.slangh).
	/// </summary>
	[StructLayout( LayoutKind.Sequential, Pack = 4 )]
	internal struct GpuEnvMap
	{
		/// <summary>
		/// World-to-probe <c>matrix3x4a_t</c>, read as a row-vector <c>float4x3</c> by shaders.
		/// </summary>
		public Vector4 Row0, Row1, Row2;
		public Vector4 BoxMins;
		public Vector4 BoxMaxs;

		/// <summary>
		/// Tint, and feathering in w.
		/// </summary>
		public Vector4 Color;

		/// <summary>
		/// Native fills it, no shader reads it.
		/// </summary>
		public Vector4 NormalizationSH;

		/// <summary>
		/// The cubemap's bindless index, flags (its <see cref="EnvMapProjection"/>), priority (sorting only), unused.
		/// </summary>
		public uint CubemapIndex, Flags, Priority, Unused;

		public const int NativeSize = 128;

		internal static void ValidateLayout()
		{
			var size = System.Runtime.CompilerServices.Unsafe.SizeOf<GpuEnvMap>();
			if ( size != NativeSize )
				throw new InvalidOperationException( $"GpuEnvMap is {size} bytes, native EnvironmentMapConstants is {NativeSize}" );
		}
	}

	GpuEnvMap[] envMaps = new GpuEnvMap[8];
	EnvMapObject[] envMapObjects = new EnvMapObject[8];
	(uint Priority, float Size, int Order)[] envMapKeys = new (uint, float, int)[8];
	GpuTexture blackCube;

	/// <summary>
	/// Visible probes past <see cref="MaxEnvMaps"/> the current view left out: the lowest priority, then the largest.
	/// </summary>
	public int EnvMapsDropped { get; private set; }

	/// <summary>
	/// Extract and pack probes by descending priority, then ascending size (<c>CLightBinnerStandard</c>), then the order
	/// they're visible in. Every visible probe is ranked before the <see cref="MaxEnvMaps"/> best are packed, so a high
	/// priority probe is never left out for a lower one.
	/// </summary>
	void PrepareEnvMaps( ReadOnlySpan<RenderObject> objects, List<int> visible )
	{
		EnvMapCount = 0;
		EnvMapsDropped = 0;
		var found = 0;

		var span = CollectionsMarshal.AsSpan( visible );
		var lightCount = 0;
		foreach ( var index in span )
		{
			if ( objects[index] is not EnvMapObject envMap )
			{
				span[lightCount++] = index;
				continue;
			}

			// A disabled probe (SceneCubemap.RenderingEnabled off) isn't ranked, so it takes no place under the cap
			if ( !envMap.Visible ) continue;

			// Ranked, then cut: the arrays grow past the cap to hold every visible probe
			if ( found == envMapObjects.Length )
			{
				Array.Resize( ref envMapObjects, found * 2 );
				Array.Resize( ref envMapKeys, found * 2 );
			}

			envMapObjects[found] = envMap;
			envMapKeys[found] = (PriorityKey( envMap.Priority ), envMap.ProjectionSize, found);
			found++;
		}

		// What's left is the lights
		visible.RemoveRange( lightCount, visible.Count - lightCount );

		EnvMapCount = Math.Min( found, MaxEnvMaps );
		EnvMapsDropped = found - EnvMapCount;
		var probes = envMapObjects.AsSpan( 0, found );
		SortBest( envMapKeys.AsSpan( 0, found ), probes, EnvMapCount );
		if ( EnvMapCount > envMaps.Length ) Array.Resize( ref envMaps, Math.Min( Math.Max( EnvMapCount, envMaps.Length * 2 ), MaxEnvMaps ) );
		for ( int i = 0; i < EnvMapCount; i++ ) envMaps[i] = probes[i].Packed;

		// Don't keep the dropped ones or removed ones alive
		envMapObjects.AsSpan( EnvMapCount ).Clear();
	}

	/// <summary>
	/// Match <c>CLightBinnerStandard</c> packing; defer cubemap indices until setup.
	/// </summary>
	internal static GpuEnvMap Pack( EnvMapObject envMap )
	{
		// Inverse TRS, including negative axes. A collapsed axis is clamped before inversion to keep the matrix finite.
		var transform = envMap.Transform;
		var size = transform.Scale;
		var scale = new Vector3( InverseAxis( size.x ), InverseAxis( size.y ), InverseAxis( size.z ) );
		var worldToLocal = Matrix.CreateTranslation( -transform.Position )
			* Matrix.CreateRotation( transform.Rotation ).Transpose()
			* Matrix.CreateScale( scale );

		var bounds = envMap.ProjectionBounds;
		var tint = envMap.Tint;

		return new GpuEnvMap
		{
			// Row vector matrix in, the rows of the column vector one out
			Row0 = new( worldToLocal.M11, worldToLocal.M21, worldToLocal.M31, worldToLocal.M41 ),
			Row1 = new( worldToLocal.M12, worldToLocal.M22, worldToLocal.M32, worldToLocal.M42 ),
			Row2 = new( worldToLocal.M13, worldToLocal.M23, worldToLocal.M33, worldToLocal.M43 ),
			BoxMins = new( bounds.Mins, 0 ),
			BoxMaxs = new( bounds.Maxs, 0 ),
			Color = new( tint.r, tint.g, tint.b, envMap.Feathering ),
			Flags = (uint)envMap.Projection,

			// Offset because it's unsigned, and flipped so higher priority sorts first
			Priority = PriorityKey( envMap.Priority ),
		};
	}

	static float InverseAxis( float scale ) => 1.0f / MathF.CopySign( MathF.Max( MathF.Abs( scale ), 1e-6f ), scale );

	static uint PriorityKey( int priority ) => (uint)(10000 + (10000 - Math.Clamp( priority, -10000, 10000 )));

	/// <summary>
	/// Resolve cubemap indices during setup; missing cubemaps reflect black.
	/// </summary>
	void ResolveCubemaps()
	{
		for ( int i = 0; i < EnvMapCount; i++ )
		{
			var cubemap = envMapObjects[i].Cubemap;
			if ( !GpuContext.HasData( cubemap ) ) cubemap = blackCube ??= RenderHost.Current.Device.LoadTexture( "dev/env_cubemap_black.vtex" );

			cubemap.KeepResident();
			envMaps[i].CubemapIndex = GpuContext.BindlessIndex( cubemap );
		}
	}
}
