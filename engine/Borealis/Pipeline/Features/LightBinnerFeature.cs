using System.Numerics;
using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Packs lights, probes and decals into a 24x16x48 cluster grid (<c>CLightBinnerStandard</c>, <c>ClusteredCullingLayer</c>).
/// Shadow indices are assigned before upload. Type-specific packing, including spot cookies, lives in the partial files.
/// </summary>
internal sealed partial class LightBinnerFeature : RenderFeature
{
	/// <summary>
	/// Native's <c>kMaxLights</c>.
	/// </summary>
	public const int MaxLights = 2048;

	const int ClusterCountX = 24, ClusterCountY = 16, ClusterCountZ = 48;
	const int ClusterCount = ClusterCountX * ClusterCountY * ClusterCountZ;
	const int MaxLightsPerCluster = 64;

	/// <summary>
	/// Native's <c>kMaxEnvMaps</c>, and the envmap slots per cluster the engine's <c>ClusteredCullingLayer</c> gives.
	/// </summary>
	public const int MaxEnvMaps = 256;
	const int MaxEnvMapsPerCluster = 32;

	static readonly StringToken LightBufferName = new( "BinnedLightBufferV2" );
	static readonly StringToken NoBakedLightShadowsName = new( "NoBakedLightShadows" );
	static readonly StringToken NoClusteredLightShadowsName = new( "NoClusteredLightShadows" );
	static readonly StringToken EnvMapBufferName = new( "BinnedEnvMapBuffer" );
	static readonly StringToken ClusterConstantsName = new( "ClusteredLightingConstants" );

	/// <summary>
	/// Shared culling and shading constants (<c>ClusteredLightingConstants</c>).
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct ClusterConstants
	{
		public Vector4 Counts;         // xyz = counts, w = total
		public Vector4 InvCounts;      // xyz = 1 / counts
		public Vector4 ZParams;        // x = log scale, y = log bias, z = near, w = far
		public Vector4 ScreenParams;   // xy = size, zw = 1 / size
		public Vector4 Capacities;     // light, envmap, decal slots per cluster; w = 1 to cull envmaps by box (not captures)
	}

	readonly UploadRing<GpuLight> lightRing = new( "Borealis lights" );
	readonly UploadRing<GpuEnvMap> envMapRing = new( "Borealis envmaps" );
	GpuLight[] lights = new GpuLight[64];
	LightObject[] packedObjects = new LightObject[64];
	float[] packedScreenSize = new float[64];
	GpuMaterial cullingShader;

	// The cluster lists: a section per item type, lights, envmaps then decals (ClusterCulling.hlsl)
	GpuBuffer<uint> clusterCounts, clusterIndices;

	// Each type's slots per cluster this frame: what the view's items need, rounded up so the index list rarely resizes
	int lightCapacity, envMapCapacity, decalCapacity;

	// CPU broad phase: four depth slices per slab, matching clustered_light_culling_cs's workgroup size.
	const int CoarseDepth = 4, CoarseSlabs = ClusterCountZ / CoarseDepth;
	const int CoarseTypes = 3;
	static readonly StringToken CoarseRangesName = new( "CoarseClusterRanges" );
	static readonly StringToken CoarseIndicesName = new( "CoarseClusterIndices" );
	[StructLayout( LayoutKind.Sequential )]
	readonly record struct CoarseRange( int Start, int Count, int Output, int Capacity );
	readonly UploadRing<CoarseRange> coarseRangeRing = new( "Borealis coarse cluster ranges" );
	readonly UploadRing<uint> coarseIndexRing = new( "Borealis coarse cluster indices" );
	readonly CoarseRange[] coarseRanges = new CoarseRange[CoarseSlabs * CoarseTypes];
	readonly uint[] coarseMasks = new uint[MaxLights + MaxEnvMaps + MaxDecals];
	uint[] coarseIndices = [];

	/// <summary>
	/// Lights - and <see cref="EnvMapObject"/>s too, through <see cref="Accepts"/>.
	/// </summary>
	public override Type ObjectType => typeof( LightObject );

	internal override bool Accepts( Type type ) => typeof( LightObject ).IsAssignableFrom( type ) || typeof( EnvMapObject ).IsAssignableFrom( type ) || typeof( DecalObject ).IsAssignableFrom( type );

	/// <summary>
	/// Environment maps binned for the current view.
	/// </summary>
	public int EnvMapCount { get; private set; }

	/// <summary>
	/// Lights binned for the current view.
	/// </summary>
	public int Count { get; private set; }

	/// <summary>
	/// The binned lights, most important first - <see cref="Count"/> of them, in their GPU order.
	/// </summary>
	internal ReadOnlySpan<LightObject> PackedLights => packedObjects.AsSpan( 0, Count );

	/// <summary>The visible lights past the most a view packs (<see cref="MaxLights"/>), which light nothing this frame.</summary>
	internal List<LightObject> Unpacked { get; } = new();

	/// <summary>
	/// The binned probes, in the order they blend.
	/// </summary>
	internal ReadOnlySpan<EnvMapObject> PackedEnvMaps => envMapObjects.AsSpan( 0, EnvMapCount );

	/// <summary>
	/// The binned lights as the GPU gets them.
	/// </summary>
	internal ReadOnlySpan<GpuLight> PackedGpuLights => lights.AsSpan( 0, Count );

	/// <summary>
	/// GPU lights, the extra suns and their baked entries, optional baked sun, then a black fallback for unmapped bake indices.
	/// </summary>
	internal ReadOnlySpan<GpuLight> UploadedLights => lights.AsSpan( 0, Count + extraLights );

	/// <summary>
	/// Bounding-sphere screen size for shadow selection (<c>CFrustum::ComputeScreenSize</c>).
	/// </summary>
	internal float ScreenSize( int packed ) => packedScreenSize[packed];

	/// <summary>
	/// Assign a projected/cube shadow index before light upload.
	/// </summary>
	internal void SetShadowMapIndex( int packed, uint shadowIndex ) => lights[packed].ShadowMapIndex = shadowIndex;

	internal override void Prepare( RenderWorld world, ViewPass pass, TransformBuffer transforms )
	{
		Count = 0;
		DynamicCount = 0;

		var objects = world.Objects;
		var extents = world.BoundsExtents;
		var visible = pass.Visible( this );
		PrepareDecals( objects, visible );
		PrepareEnvMaps( objects, visible );

		// Priority-sorted dynamic lights precede indexed baked lights (CLightBinnerStandard::CullAndSortLights).
		var span = CollectionsMarshal.AsSpan( visible );
		var ranked = RankLights( objects, extents, span, pass.View );
		Unpacked.Clear();
		var take = Math.Min( ranked, MaxLights - 2 );
		EnsureLightCapacity( take );
		for ( int i = 0; i < take; i++ )
		{
			var light = (LightObject)objects[span[i]];
			packedObjects[i] = light;
			packedScreenSize[i] = -sortKeys[i].Size;
			lights[i] = light.NativePacked ?? Pack( light );
			if ( !light.Baked ) DynamicCount++;
		}
		Count = take;
		for ( int i = take; i < ranked; i++ ) Unpacked.Add( (LightObject)objects[span[i]] );

		// Don't keep removed lights alive
		packedObjects.AsSpan( Count ).Clear();

		MapBakedLights( world.Lighting );
	}
	void EnsureLightCapacity( int count )
	{
		if ( count <= lights.Length ) return;

		// The extra suns, and their baked entries, go after the slots native's limit leaves
		var size = Math.Min( Math.Max( count, lights.Length * 2 ), MaxLights + 2 * SceneLighting.MaxExtraSuns );
		Array.Resize( ref lights, size );
		Array.Resize( ref packedObjects, size );
		Array.Resize( ref packedScreenSize, size );
	}

	/// <summary>
	/// Map bake indices to packed lights, including the sun; missing lights use a black fallback
	/// (<c>CLightBinnerStandard::AllocateLights</c>).
	/// </summary>
	void MapBakedLights( SceneLighting lighting )
	{
		bakedIndexMapping.AsSpan().Fill( -1 );

		for ( int i = 0; i < Count; i++ )
		{
			var index = packedObjects[i].BakeIndex;
			if ( index >= 0 && index < bakedIndexMapping.Length ) bakedIndexMapping[index] = i;
		}

		extraLights = 0;
		EnsureLightCapacity( Count + 2 + 2 * SceneLighting.MaxExtraSuns );
		PackExtraSuns( lighting );

		SunIndexed = lighting.SunBaked is not null && lighting.SunBakeIndex >= 0 && lighting.SunBakeIndex < bakedIndexMapping.Length;
		if ( lighting.SunBaked is { } sun && SunIndexed )
		{
			bakedIndexMapping[lighting.SunBakeIndex] = Count + extraLights;
			lights[Count + extraLights++] = sun;
		}

		var dummy = Count + extraLights;
		dummySlot = dummy;
		lights[Count + extraLights++] = default;

		foreach ( ref var mapping in bakedIndexMapping.AsSpan() )
		{
			if ( mapping < 0 ) mapping = dummy;
		}
	}

	readonly int[] bakedIndexMapping = new int[256];

	/// <summary>
	/// Whether the sun has an entry its bake index maps to: baked surfaces then get it through their baked lights, others
	/// directly. Without one every surface gets it directly, as an unbaked extra sun (<c>SunLight::PrimaryListed</c>).
	/// </summary>
	internal bool SunIndexed { get; private set; }
	int extraLights;
	int dummySlot;

	/// <summary>
	/// Whether a light the baked loop reaches through <see cref="BakedIndexMapping"/> has a shadow map: an indexed light's
	/// own, or an extra sun's. The black fallback's zeros read as a map, but it adds nothing.
	/// </summary>
	bool BakedLightsShadowed()
	{
		foreach ( var slot in bakedIndexMapping )
		{
			if ( slot != dummySlot && lights[slot].ShadowMapIndex != 0xFFFFFFFF ) return true;
		}

		return false;
	}

	/// <summary>
	/// Whether a light the clusters list (the first <see cref="DynamicCount"/>) has a shadow map.
	/// </summary>
	bool ClusteredLightsShadowed()
	{
		for ( int i = 0; i < DynamicCount; i++ )
		{
			if ( lights[i].ShadowMapIndex != 0xFFFFFFFF ) return true;
		}

		return false;
	}

	/// <summary>
	/// Where each bake index's light is in the light buffer, for <c>ViewLightingConfigV2.BakedLightIndexMapping</c>.
	/// </summary>
	internal ReadOnlySpan<int> BakedIndexMapping => bakedIndexMapping;

	/// <summary>
	/// Of the binned lights, how many are dynamic - the first ones, which the clusters hold. The rest are baked.
	/// </summary>
	public int DynamicCount { get; private set; }

	/// <summary>
	/// Baked lights binned for the current view, after the dynamic ones.
	/// </summary>
	public int BakedCount => Count - DynamicCount;

	/// <summary>
	/// Upload lights and dispatch clustering before any render pass.
	/// </summary>
	internal override void Setup( GpuContext context, RenderWorld world, ViewPass pass )
	{
		EnsureResources();

		var view = pass.View;

		var attributes = context.Attributes;

		// A specialization constant: the baked loop leaves the shadow filters out when no light it reaches has a map
		attributes.Set( NoBakedLightShadowsName, BakedLightsShadowed() ? 0 : 1 );
		attributes.Set( NoClusteredLightShadowsName, ClusteredLightsShadowed() ? 0 : 1 );

		ResolveCubemaps();
		ResolveCookies();

		PackDecals();

		// The shader tests in these logarithmic depth slices too.
		var near = MathF.Max( view.ZNear, 0.0001f );
		var far = MathF.Max( view.ZFar, near + 0.01f );
		var logScale = ClusterCountZ / MathF.Log( far / near );
		var indexCount = PrepareCoarseBins( view, near, logScale );

		// Decal extras are the only upload the culling shader also writes. Wait for any compute writes
		// to this ring slot before the transfer (including when it held animation but no longer does).
		var decalExtraBuffer = decalExtraRing.Advance( Math.Max( decalExtraWords, 1 ) );
		if ( decalExtraWords != 0 )
			context.BufferBarrier( decalExtraBuffer, GpuStage.ComputeShader | GpuStage.Transfer,
				GpuAccess.ShaderWrite | GpuAccess.TransferWrite, GpuStage.Transfer, GpuAccess.TransferWrite );

		// The uploads write separate buffers and have no intervening readers.
		GpuBuffer lightBuffer, envMapBuffer, decalBuffer;
		context.BeginBufferUploadBatch();
		try
		{
			lightBuffer = lightRing.Upload( context, UploadedLights );
			envMapBuffer = envMapRing.Upload( context, envMaps.AsSpan( 0, EnvMapCount ) );
			decalBuffer = decalRing.Upload( context, decals.AsSpan( 0, DecalCount ) );
			if ( decalExtraWords != 0 )
				context.UploadBuffer( decalExtraBuffer, decalExtras.AsSpan( 0, decalExtraWords ) );
			attributes.Set( CoarseRangesName, coarseRangeRing.Upload( context, coarseRanges ) );
			attributes.Set( CoarseIndicesName, coarseIndexRing.Upload( context, coarseIndices.AsSpan( 0, indexCount ) ) );
		}
		finally
		{
			context.EndBufferUploadBatch();
		}

		attributes.Set( LightBufferName, lightBuffer );
		attributes.Set( EnvMapBufferName, envMapBuffer );
		attributes.Set( DecalBufferName, decalBuffer );
		attributes.Set( DecalExtraBufferName, decalExtraBuffer );
		attributes.Set( "DecalAnimationExtras", decalExtraBuffer );
		attributes.Set( "ClusterItemCounts", clusterCounts );
		attributes.Set( "ClusterItemIndices", clusterIndices );

		var width = MathF.Max( view.Viewport.Width, 1 );
		var height = MathF.Max( view.Viewport.Height, 1 );

		context.SetConstants( ClusterConstantsName, new ClusterConstants
		{
			Counts = new( ClusterCountX, ClusterCountY, ClusterCountZ, ClusterCount ),
			// w: whether the sun has a baked entry (PrimarySunIndexed in sbox/light_binner.slangh), in a lane nothing else reads
			InvCounts = new( 1.0f / ClusterCountX, 1.0f / ClusterCountY, 1.0f / ClusterCountZ, SunIndexed ? 1 : 0 ),
			ZParams = new( logScale, -MathF.Log( near ) * logScale, near, far ),
			ScreenParams = new( width, height, 1.0f / width, 1.0f / height ),

			// Envmaps culled by each cluster's box in their own space, not only its bounding sphere: not in cube captures, whose
			// faces drew envmaps the box test leaves out
			Capacities = new( lightCapacity, envMapCapacity, decalCapacity, view.Capture ? 0 : 1 ),
		} );

		// Wait on readers from the previous use before overwriting the count and index buffers. The upload batch above
		// already made all inputs visible.
		const GpuStage clusterReaders = GpuStage.PreRasterizationShaders | GpuStage.FragmentShader | GpuStage.ComputeShader;
		context.BufferBarriers( ClusterBuffers(), clusterReaders, 0, GpuStage.ComputeShader, GpuAccess.ShaderWrite );
		if ( hasDecalAnimation )
			context.BufferBarrier( decalExtraBuffer, GpuStage.Transfer, GpuAccess.TransferWrite,
				GpuStage.ComputeShader, GpuAccess.ShaderRead | GpuAccess.ShaderWrite );

		// Everything in the view's set is set by now - the environment, the shadows and these - and the culling reads it
		context.WriteViewSet();

		// One thread per cluster - the dispatch divides by the shader's 4x4x4 group size, which grouped culling relies on (64 threads = two mask words).
		// Timed on its own (borealislab -passes): 0.030 ms for Construct's overview on an A10, 0.009 ms for its 3D skybox
		var scope = context.BeginGpuScope( "Light binning" );
		context.Dispatch( cullingShader, ClusterCountX, ClusterCountY, ClusterCountZ );
		context.EndGpuScope( scope );
		if ( hasDecalAnimation )
			context.BufferBarrier( decalExtraBuffer, GpuStage.ComputeShader, GpuAccess.ShaderWrite, GpuStage.FragmentShader, GpuAccess.ShaderRead );

		context.BufferBarriers( ClusterBuffers(), GpuStage.ComputeShader, GpuAccess.ShaderWrite, clusterReaders, GpuAccess.ShaderRead );
	}

	void ResolveCookies()
	{
		for ( int i = 0; i < Count; i++ )
		{
			if ( packedObjects[i]?.Cookie is not { } cookie ) continue;
			lights[i].LightCookieTextureIndex = GpuContext.BindlessIndex( cookie );
			lights[i].Flags |= LightCookieEnabled;
		}
	}

	GpuBuffer[] clusterBuffers;

	/// <summary>
	/// Culling output buffers; an array avoids iterator allocations.
	/// </summary>
	GpuBuffer[] ClusterBuffers() => clusterBuffers ??= [clusterCounts, clusterIndices];

	void EnsureResources()
	{
		cullingShader ??= RenderHost.Current.Device.MaterialFromShader( "shaders/clustered_light_culling_cs.shader" );

		clusterCounts ??= new GpuBuffer<uint>( ClusterCount * 3, GpuBuffer.UsageFlags.Structured, "Borealis ClusterItemCounts" );
	}

	/// <summary>
	/// A type's slots per cluster for <paramref name="count"/> items in the view: no more than the items, rounded up to a
	/// power of two, capped at the type's maximum.
	/// </summary>
	internal static int ClusterCapacity( int count, int max ) => count <= 0 ? 0 : Math.Min( max, (int)BitOperations.RoundUpToPowerOf2( (uint)count ) );

	int PrepareCoarseBins( RenderView view, float near, float logScale )
	{
		lightCapacity = ClusterCapacity( DynamicCount, MaxLightsPerCluster );
		envMapCapacity = ClusterCapacity( EnvMapCount, MaxEnvMapsPerCluster );
		decalCapacity = ClusterCapacity( DecalCount, MaxDecalsPerCluster );
		ReadOnlySpan<int> itemCounts = [DynamicCount, EnvMapCount, DecalCount];
		ReadOnlySpan<int> capacities = [lightCapacity, envMapCapacity, decalCapacity];
		Span<int> counts = stackalloc int[CoarseSlabs * CoarseTypes];
		counts.Clear();
		Span<float> edges = stackalloc float[CoarseSlabs + 1];
		for ( int slab = 0; slab <= CoarseSlabs; slab++ )
			edges[slab] = near * MathF.Exp( slab * CoarseDepth / logScale );

		var eye = view.Position;
		var forward = view.Rotation.Forward;
		int at = 0;
		for ( int type = 0; type < CoarseTypes; type++ )
		{
			for ( int i = 0; i < itemCounts[type]; i++ )
			{
				var (centre, extent) = CoarseDepthBounds( type, i, eye, forward, view.Capture );
				var lo = centre - extent;
				var hi = centre + extent;
				var finite = float.IsFinite( lo ) && float.IsFinite( hi );
				uint mask = 0;
				for ( int slab = 0; slab < CoarseSlabs; slab++ )
				{
					// Slightly wider than the shader's 0.99/1.01 to cover CPU/GPU rounding.
					if ( finite && (hi < edges[slab] * 0.985f || lo > edges[slab + 1] * 1.015f) ) continue;
					mask |= 1u << slab;
					counts[slab * CoarseTypes + type]++;
				}
				coarseMasks[at++] = mask;
			}
		}

		int entries = 0, output = 0;
		for ( int slot = 0; slot < coarseRanges.Length; slot++ )
		{
			var count = counts[slot];
			var capacity = Math.Min( capacities[slot % CoarseTypes], count );
			coarseRanges[slot] = new( entries, count, output, capacity );
			counts[slot] = entries;
			entries += count;
			output += ClusterCountX * ClusterCountY * CoarseDepth * capacity;
		}

		if ( coarseIndices.Length < entries ) Array.Resize( ref coarseIndices, Math.Max( entries, coarseIndices.Length * 2 ) );
		at = 0;
		for ( int type = 0; type < CoarseTypes; type++ )
		{
			for ( uint item = 0; item < itemCounts[type]; item++ )
			{
				for ( var mask = coarseMasks[at++]; mask != 0; mask &= mask - 1 )
				{
					var slot = BitOperations.TrailingZeroCount( mask ) * CoarseTypes + type;
					coarseIndices[counts[slot]++] = item;
				}
			}
		}

		SizeClusterIndices( Math.Max( output, 1 ) );
		return entries;
	}

	(float Centre, float Extent) CoarseDepthBounds( int type, int item, Vector3 eye, Vector3 forward, bool capture )
	{
		if ( type == 0 )
		{
			ref readonly var light = ref lights[item];
			var position = new Vector3( light.Row0.w, light.Row1.w, light.Row2.w );
			// The cluster's spot bounding sphere can reach beyond the light's range sphere.
			var radius = light.SpotLightInnerOuterConeCosines.x != 0 ? light.Radius * 2 : light.Radius;
			return (Vector3.Dot( position - eye, forward ), radius);
		}
		if ( type == 2 )
		{
			ref readonly var decal = ref decals[item];
			var halfSize = new Vector3( 0.5f / decal.Scale.x, 0.5f / decal.Scale.y, 0.5f / decal.Scale.z );
			return (Vector3.Dot( -decal.Position - eye, forward ), halfSize.Length);
		}
		// Captures only do a sphere/box test on the GPU: don't tighten it to a projected probe box.
		if ( capture ) return (0, float.PositiveInfinity);
		var probe = envMapObjects[item];
		var transform = probe.Transform;
		if ( MathF.Abs( transform.Scale.x ) < 1e-6f || MathF.Abs( transform.Scale.y ) < 1e-6f || MathF.Abs( transform.Scale.z ) < 1e-6f )
			return (0, float.PositiveInfinity);
		var bounds = probe.ProjectionBounds;
		var localForward = (transform.Rotation.Inverse * forward) * transform.Scale;
		var halfExtent = bounds.Size * 0.5f + new Vector3( MathF.Max( probe.Feathering, 0 ) + 1.5f );
		var depth = Vector3.Dot( transform.Position - eye, forward ) + Vector3.Dot( bounds.Center, localForward );
		var reach = Vector3.Dot( halfExtent, new Vector3( MathF.Abs( localForward.x ), MathF.Abs( localForward.y ), MathF.Abs( localForward.z ) ) );
		return (depth, reach);
	}

	/// <summary>Capacity of the live slabs, keeping room until its required size falls below a quarter.</summary>
	void SizeClusterIndices( int needed )
	{
		if ( clusterIndices is not null && clusterIndices.ElementCount >= needed && clusterIndices.ElementCount / 4 < needed ) return;

		clusterIndices?.Dispose();
		clusterIndices = new GpuBuffer<uint>( needed, GpuBuffer.UsageFlags.Structured, "Borealis ClusterItemIndices" );
		clusterBuffers = null;
	}

	internal override void Dispose()
	{
		// Material.FromShader is shared with other renderers; do not destroy it.
		cullingShader = null;
		lightRing.Dispose();
		envMapRing.Dispose();
		decalRing.Dispose();
		decalExtraRing.Dispose();
		coarseRangeRing.Dispose();
		coarseIndexRing.Dispose();
		clusterCounts?.Dispose();
		clusterIndices?.Dispose();
		clusterCounts = clusterIndices = null;
		clusterBuffers = null;
	}
}
