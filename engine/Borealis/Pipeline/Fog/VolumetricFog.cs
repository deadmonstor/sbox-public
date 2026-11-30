using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Borealis.Gpu;

namespace Borealis;

/// <summary>
/// Per-camera fog, ported from <c>CVolumetricFog</c>/<c>CVolumetricFogRenderer</c> (scenesystem/utils/volumetricfog.cpp).
/// Lights, temporally blends and integrates froxels with <c>cs_volumetric_fog.shader</c> for the next frame.
/// </summary>
internal sealed class VolumetricFog : IDisposable
{
	const int ThreadGroupSize = 8;

	/// <summary>Native's <c>volume_fog_*</c> defaults: froxels across, down and deep.</summary>
	public static Vector3Int DefaultSize => new( 240, 160, 64 );

	// The froxels it's made with (RenderHost.VolumetricFogSize), width and height a whole number of thread groups
	int width = 240, height = 160, depth = 64;
	const float DitherScale = 3.0f;

	// Frames without fog to scatter (no volumes, or no scattering) before the volumes are let go
	internal const int IdleFramesBeforeRelease = 100;
	const int BrickSize = 16;

	static readonly StringToken ConstantBufferName = new( "VolumetricFogConstantBuffer_t" );
	static readonly StringToken JitterOffsetName = new( "g_nJitterOffset" );
	static readonly StringToken BakedFogCombo = new( "D_ENABLE_BAKED_FOG_TEXTURE" );
	static readonly StringToken IblIndirectCombo = new( "D_INDIRECT_LIGHTING_FROM_IBL" );
	static readonly StringToken PassCombo = new( "D_PASS" );
	static readonly StringToken InBakedFogName = new( "InBakedFogTexture" );
	static readonly StringToken InLightingName = new( "InLightingTexture" );
	static readonly StringToken InAccumulationName = new( "InAccumulationTexture" );
	static readonly StringToken OutLightingName = new( "OutLightingTexture" );
	static readonly StringToken OutAccumulationName = new( "OutAccumulationTexture" );
	static readonly StringToken OutScatteringName = new( "OutScatteringTexture" );
	static readonly StringToken InDepthCutoffName = new( "InFogDepthCutoff" );
	static readonly StringToken LastDepthCutoffName = new( "LastFogDepthCutoff" );
	static readonly StringToken OutDepthCutoffName = new( "OutFogDepthCutoff" );
	static readonly StringToken VolumesName = new( "FogVolumes" );
	static readonly StringToken BricksName = new( "FogBrickEntries" );

	/// <summary>
	/// Mirrors <c>CVolumetricFog::VolumetricFogConstantBuffer_t</c> with Borealis's froxel bounds and ray origins.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	unsafe struct Constants
	{
		public Vector4 ViewDX, ViewDY, ViewCorner, ViewPos, ViewDir;
		public Matrix LastViewFrustum;
		public Vector4 NearFarClipPlaneReciprocal, VolumeScaleShiftNearFar, AnisotropyScatteringXYJitterScale;
		public Vector4 IndirectBBScaleStrength, IndirectBBOffset;
		public Vector4 PostWorldToFrustumScale, PostWorldToFrustumBias;
		public Vector4 ThreadToVoxelScale, ThreadToVoxelBias;
		public Vector4 FogFadeInScaleBias;
		public fixed uint WidthHeightDepth[4];
		public Vector4 OoWidthHeightDepth;
		public fixed int FroxelMin[4];
		public fixed int FroxelMax[4];
		public Vector4 ViewOriginDX, ViewOriginDY, ViewOriginCorner;
	}

	[StructLayout( LayoutKind.Sequential )]
	readonly record struct VolumeData( Matrix WorldToLocal, Vector4 Mins, Vector4 Maxs, Vector4 ColorExponent );
	readonly record struct BrickRange( Vector3Int Min, Vector3Int Max );
	readonly List<VolumeData> visibleVolumes = new();
	readonly List<BrickRange> coverage = new();
	readonly UploadRing<VolumeData> volumeRing = new( "Borealis fog volumes" );
	readonly UploadRing<uint> brickRing = new( "Borealis fog brick entries" );
	int[] brickCursors = [];
	uint[] brickEntries = [];
	int brickWords;

	sealed class LightingScratch
	{
		internal int Users;
		internal GpuTexture Texture;
	}

	// Only fog dispatches use the lighting image, in one graphics command list. Histories remain camera-local.
	static readonly ConditionalWeakTable<GpuDevice, Dictionary<Vector3Int, LightingScratch>> scratch = new();
	Dictionary<Vector3Int, LightingScratch> deviceScratch;
	LightingScratch lightingScratch;

	Constants constants;
	Vector3Int litFroxels;
	IntPtr constantBuffer;
	GpuTexture lighting, fogVolume;
	readonly GpuTexture[] accumulated = new GpuTexture[2];
	readonly GpuTexture[] depthCutoff = new GpuTexture[2];
	static readonly ConditionalWeakTable<GpuDevice, GpuTexture> opaqueBlack = new();
	GpuMaterial computeShader;

	uint frameOffset;

	// The jitter's random offsets, from the same seed every time, so the fog's frames repeat run to run
	Random jitter;
	int idleFrames;

	float scattering, anisotropy, farClip = 1000, fadeInStart = 20, fadeInEnd = 100, indirectStrength;
	GpuTexture bakedTexture;
	Vector3 boxMin, boxMax;

	// The projection and depth mapping of the last integrated volume, not the view currently drawing.
	readonly record struct FogMapping( Matrix Projection, float Near, float Far )
	{
		public float Range => Far - Near;
		public Vector4 Scale => new( 0.5f, 0.5f, 1.0f / Range, 1.0f );
		public Vector4 Bias => new( 0.5f, 0.5f, -Near / Range, 0.0f );
	}

	FogMapping? history;
	RenderWorld historyWorld;
	RenderView historyView;
	Vector3 historyPosition;
	Rotation historyRotation;

	/// <summary>
	/// Whether fog is enabled, has volumes and remains active (<c>CRenderingPipelineStandard::AddLayersToView</c>).
	/// </summary>
	public bool Active { get; private set; }

	/// <summary>Whether it reads the sun's shadow maps along view rays: active, without a baked texture holding the sun's light.</summary>
	internal bool ReadsSunShadows => Active && bakedTexture is null;

	/// <summary>
	/// Forward fog texture, or opaque black without an integrated frame (<c>GetFogVolumeTexture</c>).
	/// </summary>
	public GpuTexture FogVolumeTexture => Active && history.HasValue ? fogVolume : OpaqueBlack;

	/// <summary>
	/// No-fog fallback: opaque black 2x2x2 (<c>SCENE_TXTR_OPAQUE_BLACK_2x2x2</c>), one per device: a texture of one device
	/// isn't another's.
	/// </summary>
	public static GpuTexture OpaqueBlack => opaqueBlack.GetValue( RenderHost.Current.Device, static device => device.CreateTexture(
		TextureDesc.Volume( 2, 2, 2, TextureFormat.RGBA8888 ) with { Data = OpaqueBlackData() }, "Borealis opaque black 2x2x2" ) );

	static byte[] OpaqueBlackData()
	{
		var data = new byte[2 * 2 * 2 * 4];
		for ( int i = 3; i < data.Length; i += 4 ) data[i] = 255;
		return data;
	}

	/// <summary>
	/// Update settings and history, then create resources on the main thread before setup
	/// (<c>SetParams</c>, <c>FrameUpdate</c>, <c>CreateRendererSingleUse</c>). Disabling fog, in its settings or by the host
	/// not <paramref name="allowed"/> it (<c>r_enable_volume_fog</c>), releases resources.
	/// </summary>
	public void BeginFrame( VolumetricFogSettings settings, bool hasVolumes, bool allowed = true, Vector3Int? size = null )
	{
		Active = false;
		// A positive draw distance must also leave a representable reciprocal for the depth mapping.
		if ( !settings.Enabled || !allowed || !(settings.DrawDistance >= 1.17549435e-38f * 2) || !float.IsFinite( settings.DrawDistance ) )
		{
			Release();
			return;
		}

		// SetParams: scattering scaled into what the shader wants
		scattering = settings.Scattering * 0.0022f;
		if ( !hasVolumes || scattering == 0.0f )
		{
			InvalidateHistory();
			if ( fogVolume is not null && ++idleFrames >= IdleFramesBeforeRelease ) Release();
			return;
		}

		idleFrames = 0;
		Resize( size ?? RenderHost.Current.VolumetricFogSize );
		farClip = settings.DrawDistance;
		fadeInStart = settings.FadeInStart;
		fadeInEnd = settings.FadeInEnd;
		indirectStrength = settings.IndirectStrength;
		bakedTexture = settings.BakedIndirectTexture;
		anisotropy = settings.Anisotropy;

		EnsureResources();
		if ( !history.HasValue ) ResetHistory();
		Active = true;
	}

	/// <summary>
	/// Take the froxels the host asks for (the fog quality's), width and height rounded down to whole thread groups; a change
	/// lets the volumes go, to be made again at the new size.
	/// </summary>
	void Resize( Vector3Int size )
	{
		var x = Math.Max( size.x & ~(ThreadGroupSize - 1), ThreadGroupSize );
		var y = Math.Max( size.y & ~(ThreadGroupSize - 1), ThreadGroupSize );
		var z = Math.Clamp( size.z, 2, 256 );
		if ( x == width && y == height && z == depth ) return;

		Release();
		(width, height, depth) = (x, y, z);
	}

	/// <summary>The froxels across, down and deep it draws with now.</summary>
	internal Vector3Int Size => new( width, height, depth );

	/// <summary>The phase function's anisotropy and the scattering, scaled, it draws with now (its constants').</summary>
	internal (float Anisotropy, float Scattering) Scatters => (anisotropy, scattering);

	/// <summary>The froxels the integrate pass writes, which forward shading reads; null while it holds none.</summary>
	internal GpuTexture Volume => fogVolume;

	/// <summary>
	/// Create volumes (<c>EnsureGPUResources</c>).
	/// </summary>
	void EnsureResources()
	{
		if ( fogVolume is not null ) return;

		// volume_fog_intermediate_textures_hdr is on by default
		var device = RenderHost.Current.Device;
		deviceScratch = scratch.GetValue( device, static _ => new() );
		lock ( deviceScratch )
		{
			if ( !deviceScratch.TryGetValue( Size, out lightingScratch ) )
				deviceScratch.Add( Size, lightingScratch = new() { Texture = MakeVolume( "fog lighting scratch" ) } );
			lightingScratch.Users++;
			lighting = lightingScratch.Texture;
		}
		accumulated[0] = MakeVolume( "accumulated_fog_rt0" );
		accumulated[1] = MakeVolume( "accumulated_fog_rt1" );
		fogVolume = MakeVolume( "volumetric_fog_rt0" );

		for ( int i = 0; i < depthCutoff.Length; i++ )
			depthCutoff[i] = device.CreateTexture( TextureDesc.Target( width, height, TextureFormat.R32F ) with { RenderTarget = false, Storage = true }, "Borealis fog column depth" );
		computeShader ??= device.LoadMaterial( "materials/dev/cs_volumetric_fog.vmat" );
		constantBuffer = GpuContext.CreateConstantBuffer( Unsafe.SizeOf<Constants>() );
	}

	void ResetHistory()
	{
		frameOffset = 0;
		jitter = new Random( 0 );
	}

	GpuTexture MakeVolume( string name ) => RenderHost.Current.Device.CreateTexture( TextureDesc.Volume( width, height, depth, TextureFormat.RGBA16161616F ) with { Storage = true }, $"Borealis {name}" );

	void Release()
	{
		if ( lightingScratch is not null )
		{
			lock ( deviceScratch )
			{
				if ( --lightingScratch.Users == 0 )
				{
					deviceScratch.Remove( Size );
					lightingScratch.Texture.Dispose();
				}
			}
			lightingScratch = null;
			deviceScratch = null;
		}
		volumeRing.Dispose();
		brickRing.Dispose();
		for ( int i = 0; i < depthCutoff.Length; i++ )
		{
			depthCutoff[i]?.Dispose();
			depthCutoff[i] = null;
		}
		accumulated[0]?.Dispose();
		accumulated[1]?.Dispose();
		fogVolume?.Dispose();
		lighting = fogVolume = accumulated[0] = accumulated[1] = null;
		parameters = null;

		// The baked fog is the settings', held only while it's drawn with: an idle fog lets it go with its volumes
		bakedTexture = null;
		InvalidateHistory();

		if ( constantBuffer != IntPtr.Zero ) GpuContext.DestroyConstantBuffer( constantBuffer );
		constantBuffer = IntPtr.Zero;
	}

	float NearClip => farClip / depth;

	/// <summary>Forget history from a frame that was never submitted.</summary>
	internal void InvalidateHistory() => history = null;

	/// <summary>Keep integrated fog only for a continuous view of the world that produced it.</summary>
	internal void MatchHistory( RenderWorld world, RenderView view )
	{
		if ( !ReferenceEquals( historyWorld, world ) || !ReferenceEquals( historyView, view )
			|| (history.HasValue && RenderView.PoseCutsHistory( historyPosition, historyRotation, view.Position, view.Rotation )) )
			InvalidateHistory();

		(historyWorld, historyView) = (world, view);
	}

	/// <summary>
	/// World-to-fog shading constants for <c>PerViewConstantBufferVR_t</c> (<c>GetShadingConstants</c>).
	/// </summary>
	public void FillShadingConstants( ref ViewEnvironment.ViewConstantsVRData vr, RenderView view, Matrix? fromWorld = null )
	{
		var mapping = history ?? new FogMapping( FogProjection( view ), NearClip, farClip );
		var dither = mapping.Far * DitherScale / 600.0f;

		vr.VolumetricFogEnabled = 1;
		vr.VolFogVolumeScaleShiftNearRange = new( 1.0f / depth, 0.0f, mapping.Near, mapping.Range );
		vr.VolFogDitherScaleBias = new( dither, -0.5f * dither, 0.0f, 0.0f );
		vr.VolFogPostWorldToFrustumScale = mapping.Scale;
		vr.VolFogPostWorldToFrustumBias = mapping.Bias;

		// The fog uses linear view depth rather than device Z.
		// Transform skybox positions into the main world first (skyboxToWorld).
		var toFog = fromWorld is { } toWorld ? toWorld * mapping.Projection : mapping.Projection;
		vr.VolFogFromWorld0 = toFog;
		vr.VolFogFromWorld1 = toFog;
	}

	static Matrix FogProjection( RenderView view )
	{
		var projection = view.UnjitteredWorldToProjection;
		var forward = view.Rotation.Forward;
		projection.M13 = forward.x;
		projection.M23 = forward.y;
		projection.M33 = forward.z;
		projection.M43 = -Vector3.Dot( view.Position, forward );
		return projection;
	}

	/// <summary>
	/// <c>CVolumetricFogRenderer::Render</c>: the constants for this view, then the lighting and integrate passes over the froxels.
	/// </summary>
	public void Render( GpuContext rc, RenderView view, List<FogVolume> volumes, bool hasDepthChain = true )
	{
		if ( !Active ) return;

		var mapping = new FogMapping( FogProjection( view ), NearClip, farClip );
		SetupConstants( view, volumes, mapping );
		constants.NearFarClipPlaneReciprocal.w = hasDepthChain ? 1.0f : 0.0f;

		// Its own parameters over the context's (the view's lights, shadows, depth chain): a dispatch given them binds the
		// froxels it writes as storage, which one with the context's alone binds as their placeholder (it writes nothing)
		var parameters = this.parameters ??= RenderHost.Current.Device.CreateParameters();

		// volume_fog_jitter_offset_random is on: a random blue noise offset each frame
		parameters.Set( JitterOffsetName, jitter.Next( 0, 128 ) );
		// Fixed view constants and variable-sized volume data are uploaded separately.
		rc.SetConstantBuffer( ConstantBufferName, constantBuffer, constants );
		parameters.SetCombo( BakedFogCombo, bakedTexture is not null ? 1 : 0 );
		parameters.SetCombo( IblIndirectCombo, 1 );

		parameters.Set( InBakedFogName, bakedTexture ?? OpaqueBlack );
		parameters.Set( InLightingName, lighting );
		parameters.Set( InAccumulationName, accumulated[frameOffset] );
		parameters.Set( OutLightingName, lighting );
		parameters.Set( OutAccumulationName, accumulated[frameOffset ^ 1] );
		parameters.Set( OutScatteringName, fogVolume );
		parameters.Set( InDepthCutoffName, depthCutoff[frameOffset ^ 1] );
		parameters.Set( LastDepthCutoffName, depthCutoff[frameOffset] );
		parameters.Set( OutDepthCutoffName, depthCutoff[frameOffset ^ 1] );
		if ( visibleVolumes.Count > 0 )
		{
			parameters.Set( VolumesName, volumeRing.Upload( rc, CollectionsMarshal.AsSpan( visibleVolumes ) ) );
			parameters.Set( BricksName, brickRing.Upload( rc, brickEntries.AsSpan( 0, brickWords ) ) );
		}

		for ( int pass = 0; pass < PassNames.Length; pass++ )
		{
			var scope = rc.BeginGpuScope( PassNames[pass] );
			parameters.SetCombo( PassCombo, pass );
			// Lighting handles one covered froxel per thread; cutoff and integration handle one column per thread.
			var recorded = pass == 1
				? litFroxels.x <= 0 || litFroxels.y <= 0 || litFroxels.z <= 0
					|| rc.TryDispatch( computeShader, parameters, litFroxels.x, litFroxels.y, litFroxels.z )
				: rc.TryDispatch( computeShader, parameters, width, height, 1 );
			rc.EndGpuScope( scope );
			if ( !recorded ) return;
		}

		// What the next frame's draws read, sampled
		rc.BarrierComputeToPixelShaderRead( fogVolume );
		history = mapping;
		(historyPosition, historyRotation) = (view.Position, view.Rotation);
		frameOffset ^= 1;
	}

	ShaderParameters parameters;

	// One GPU scope per FogPasses shader variant.
	static readonly string[] PassNames = ["VolumetricFog Depth Cutoff", "VolumetricFog Lighting", "VolumetricFog Integrate"];

	/// <summary>
	/// Fill froxel rays, reprojection, depth slices and the lists of visible volumes for each brick.
	/// </summary>
	unsafe void SetupConstants( RenderView view, List<FogVolume> volumes, in FogMapping mapping )
	{
		CalculateBounds( volumes );

		// Unproject each corner at unit view depth, keeping the ray's origin separately for parallel projections.
		var forward = view.Rotation.Forward;
		var projection = view.UnjitteredViewToProjection;
		var projectionToView = projection.Inverted;
		var viewToWorld = view.WorldToViewRotation.Transpose();
		var clipZ = projectionToView.Transform( new Vector4( 0, 0, 1, 0 ) );
		var varyingClipW = projection.M14 != 0.0f || projection.M24 != 0.0f;

		void CornerRay( float x, float y, out Vector4 origin, out Vector4 direction )
		{
			var corner = projectionToView.Transform( new Vector4( x, y, 0, 1 ) );
			// Eliminate clip Z so (origin + direction * depth) / origin.w lies at the requested view depth.
			origin = viewToWorld.Transform( corner * clipZ.z - clipZ * corner.z );
			direction = viewToWorld.Transform( corner * clipZ.w - clipZ * corner.w );
		}

		CornerRay( -1, -1, out var origin0, out var ray0 );
		CornerRay( 1, -1, out var origin1, out var ray1 );
		CornerRay( -1, 1, out var origin2, out var ray2 );

		var rayScale = varyingClipW ? 1.0f : 1.0f / origin0.w;
		var dx = (ray1 - ray0) * rayScale;
		var dy = (ray2 - ray0) * rayScale;

		var camera = view.Position;
		constants.ViewDX = dx * (1.0f / width);
		constants.ViewDY = dy * (1.0f / height);
		constants.ViewCorner = ray0 * rayScale;
		constants.ViewOriginDX = (origin1 - origin0) * (rayScale / width);
		constants.ViewOriginDY = (origin2 - origin0) * (rayScale / height);
		constants.ViewOriginCorner = origin0 * rayScale;
		constants.ViewPos = new( camera, varyingClipW ? 1.0f : 0.0f );
		constants.ViewDir = new( forward, varyingClipW || projection.M13 != 0.0f || projection.M23 != 0.0f ? 1.0f : 0.0f );

		// Reproject camera-relative positions using the current camera offset and the mapping of the previous volume.
		var previous = history ?? mapping;
		constants.LastViewFrustum = Matrix.CreateTranslation( camera ) * previous.Projection;

		constants.AnisotropyScatteringXYJitterScale = new( anisotropy, scattering, dx.Length, dy.Length );

		var near = NearClip;
		var clipRange = farClip - near;
		constants.NearFarClipPlaneReciprocal = new( near, 1.0f / clipRange, farClip, 0.0f );
		constants.PostWorldToFrustumScale = new( 0.5f, 0.5f, 1.0f / previous.Range, history.HasValue ? 1.0f : 0.0f );
		constants.PostWorldToFrustumBias = previous.Bias;
		constants.ThreadToVoxelScale = new( 2.0f / width, 2.0f / height, clipRange / depth, -near * farClip / clipRange );
		constants.ThreadToVoxelBias = new( 1.0f / width - 1.0f, 1.0f / height - 1.0f, near + 0.5f * clipRange / depth, (1.0f + (farClip + near) / clipRange) / 2.0f );

		var bbScale = new Vector3( 1.0f / (boxMax.x - boxMin.x), 1.0f / (boxMax.y - boxMin.y), 1.0f / (boxMax.z - boxMin.z) );
		constants.IndirectBBScaleStrength = new( bbScale, indirectStrength );
		constants.IndirectBBOffset = new( -(boxMin * bbScale), 0.0f );
		constants.VolumeScaleShiftNearFar = new( 1.0f / depth, 0.0f, near, clipRange );

		PlanBricks( view, volumes, near, clipRange, camera, forward, view.WorldToViewRotation * projection );

		// The brick planner expands each volume for jitter and for the temporal filter's guard cells.
		litFroxels = new( constants.FroxelMax[0] - constants.FroxelMin[0], constants.FroxelMax[1] - constants.FroxelMin[1], constants.FroxelMax[2] - constants.FroxelMin[2] );

		var fadeStart = fadeInStart < 0.0f ? fadeInEnd + fadeInStart : fadeInStart;
		if ( fadeInEnd > 0.0f && fadeStart < fadeInEnd )
		{
			var scale = 1.0f / (fadeInEnd - fadeStart);
			constants.FogFadeInScaleBias = new( scale, -fadeStart * scale, 0.0f, 0.0f );
		}
		else
		{
			constants.FogFadeInScaleBias = new( 0.0f, 1.0f, 0.0f, 0.0f );
		}

		constants.WidthHeightDepth[0] = (uint)width;
		constants.WidthHeightDepth[1] = (uint)height;
		constants.WidthHeightDepth[2] = (uint)depth;
		constants.WidthHeightDepth[3] = 0;
		constants.OoWidthHeightDepth = new( 1.0f / width, 1.0f / height, 1.0f / depth, 0.0f );
	}

	unsafe void PlanBricks( RenderView view, List<FogVolume> volumes, float near, float range, Vector3 camera, Vector3 forward, in Matrix projection )
	{
		visibleVolumes.Clear();
		coverage.Clear();
		var brickSize = new Vector3Int( (width + BrickSize - 1) / BrickSize, (height + BrickSize - 1) / BrickSize, (depth + BrickSize - 1) / BrickSize );
		int binCount = brickSize.x * brickSize.y * brickSize.z;
		if ( brickCursors.Length < binCount ) Array.Resize( ref brickCursors, binCount );
		Array.Clear( brickCursors, 0, binCount );

		Vector3Int first = Size, end = default;
		var frustum = view.Frustum;
		foreach ( var volume in volumes )
		{
			var bounds = volume.Bounds;
			var size = bounds.Maxs - bounds.Mins;
			if ( !(volume.Strength > 0) || size.x <= 0 || size.y <= 0 || size.z <= 0 ) continue;
			var localToWorld = Matrix.CreateRotation( volume.Transform.Rotation ) * Matrix.CreateTranslation( volume.Transform.Position );
			TransformBox( localToWorld, bounds.Mins, bounds.Maxs, out var worldMin, out var worldMax );
			var center = (worldMin + worldMax) * 0.5f;
			var extents = (worldMax - worldMin) * 0.5f;
			var viewDepth = Vector3.Dot( center - camera, forward );
			var depthExtent = Vector3.Dot( extents, forward.Abs() );
			if ( viewDepth + depthExtent <= 0 || viewDepth - depthExtent >= farClip || !frustum.Intersects( center, extents ) ) continue;

			var low = new Vector2( float.MaxValue );
			var high = new Vector2( -float.MaxValue );
			for ( int c = 0; c < 8; c++ )
			{
				var point = new Vector3( (c & 1) != 0 ? worldMax.x : worldMin.x, (c & 2) != 0 ? worldMax.y : worldMin.y, (c & 4) != 0 ? worldMax.z : worldMin.z ) - camera;
				var clip = projection.Transform( new Vector4( point, 1.0f ) );
				if ( clip.w <= 0 )
				{
					low = Vector2.Zero;
					high = new( width, height );
					break;
				}
				var uv = new Vector2( (0.5f + 0.5f * clip.x / clip.w) * width, (0.5f + 0.5f * clip.y / clip.w) * height );
				low = Vector2.Min( low, uv );
				high = Vector2.Max( high, uv );
			}

			float minZ = MathF.Sqrt( MathF.Max( 0, (viewDepth - depthExtent - near) / range ) ) * depth;
			float maxZ = MathF.Sqrt( MathF.Max( 0, (viewDepth + depthExtent - near) / range ) ) * depth;
			var min = new Vector3Int( Froxel( MathF.Floor( low.x ) - 1, width ), Froxel( MathF.Floor( low.y ) - 1, height ), Froxel( MathF.Floor( minZ ) - 1, depth ) );
			var max = new Vector3Int( Froxel( MathF.Ceiling( high.x ) + 1, width ), Froxel( MathF.Ceiling( high.y ) + 1, height ), Froxel( MathF.Ceiling( maxZ ) + 2, depth ) );
			if ( min.x >= max.x || min.y >= max.y || min.z >= max.z ) continue;

			first = new( Math.Min( first.x, min.x ), Math.Min( first.y, min.y ), Math.Min( first.z, min.z ) );
			end = new( Math.Max( end.x, max.x ), Math.Max( end.y, max.y ), Math.Max( end.z, max.z ) );

			var color = volume.Color;
			visibleVolumes.Add( new( localToWorld.Inverted.Transpose(), new( bounds.Mins, volume.Spherical ? 1 : 0 ),
				new( bounds.Maxs, volume.Strength ), new( color.r, color.g, color.b, volume.Exponent ) ) );
			var lo = new Vector3Int( min.x / BrickSize, min.y / BrickSize, min.z / BrickSize );
			var hi = new Vector3Int( (max.x - 1) / BrickSize, (max.y - 1) / BrickSize, (max.z - 1) / BrickSize );
			coverage.Add( new( lo, hi ) );
			for ( int z = lo.z; z <= hi.z; ++z )
				for ( int y = lo.y; y <= hi.y; ++y )
					for ( int x = lo.x; x <= hi.x; ++x )
						brickCursors[(z * brickSize.y + y) * brickSize.x + x]++;
		}

		constants.FroxelMin[0] = first.x; constants.FroxelMin[1] = first.y; constants.FroxelMin[2] = first.z;
		constants.FroxelMax[0] = end.x; constants.FroxelMax[1] = end.y; constants.FroxelMax[2] = end.z;
		if ( visibleVolumes.Count == 0 ) return;

		var words = binCount * 2;
		for ( int bin = 0; bin < binCount; ++bin ) words += brickCursors[bin];
		if ( brickEntries.Length < words ) Array.Resize( ref brickEntries, Math.Max( words, brickEntries.Length * 2 ) );
		brickWords = words;
		int at = binCount * 2;
		for ( int bin = 0; bin < binCount; ++bin )
		{
			brickEntries[bin * 2] = (uint)at;
			at += brickCursors[bin];
			brickEntries[bin * 2 + 1] = (uint)at;
			brickCursors[bin] = (int)brickEntries[bin * 2];
		}

		// World order is the tie break for equal volume strengths.
		for ( int i = 0; i < coverage.Count; ++i )
		{
			var (lo, hi) = coverage[i];
			for ( int z = lo.z; z <= hi.z; ++z )
				for ( int y = lo.y; y <= hi.y; ++y )
					for ( int x = lo.x; x <= hi.x; ++x )
						brickEntries[brickCursors[(z * brickSize.y + y) * brickSize.x + x]++] = (uint)i;
		}
	}

	static int Froxel( float froxel, int size ) => (int)Math.Clamp( froxel, 0, size );

	/// <summary>
	/// <c>CalculateBounds</c>: the box around every volume's corners in the world, which a baked fog texture covers.
	/// </summary>
	void CalculateBounds( List<FogVolume> volumes )
	{
		boxMin = new( float.MaxValue );
		boxMax = new( -float.MaxValue );
		for ( int i = 0; i < volumes.Count; i++ )
		{
			var volume = volumes[i];
			var localToWorld = Matrix.CreateRotation( volume.Transform.Rotation ) * Matrix.CreateTranslation( volume.Transform.Position );
			TransformBox( localToWorld, volume.Bounds.Mins, volume.Bounds.Maxs, out var min, out var max );
			boxMin = Vector3.Min( boxMin, min );
			boxMax = Vector3.Max( boxMax, max );
		}
	}

	/// <summary>
	/// A box's eight corners through <paramref name="matrix"/>, and the box around them.
	/// </summary>
	static void TransformBox( in Matrix matrix, Vector3 mins, Vector3 maxs, out Vector3 min, out Vector3 max )
	{
		min = new( float.MaxValue );
		max = new( -float.MaxValue );
		for ( int c = 0; c < 8; c++ )
		{
			var corner = new Vector3( (c & 1) != 0 ? maxs.x : mins.x, (c & 2) != 0 ? maxs.y : mins.y, (c & 4) != 0 ? maxs.z : mins.z );
			var point = matrix.Transform( corner );
			min = Vector3.Min( min, point );
			max = Vector3.Max( max, point );
		}
	}

	public void Dispose() => Release();
}
