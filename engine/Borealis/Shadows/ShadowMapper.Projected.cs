using System.Numerics;
using System.Runtime.InteropServices;

namespace Borealis.Shadows;

internal partial class ShadowMapper
{
	[StructLayout( LayoutKind.Sequential )]
	internal struct GPUProjectedShadow
	{
		public Matrix WorldToShadowMatrix;
		public int ShadowMapTextureIndex;
		public float InvShadowMapRes;
		public float ShadowHardness;
	}

	/// <summary>
	/// All projected shadows for this view
	/// </summary>
	List<GPUProjectedShadow> GPUProjectedShadows { get; set; } = new();

	/// <summary>
	/// Finds a cached shadow map or creates a new one.
	/// This is for a single shadow map like a spot light
	/// </summary>
	internal unsafe uint FindOrCreateProjectedShadowMap( in ShadowLight light, float flScreenSize )
	{
		// Cull shadows below the screen size threshold
		if ( flScreenSize < (SizeCullThreshold / 100.0f) )
		{
			Denied = ShadowDenial.TooSmall;
			return InvalidShadowIndex;
		}

		// Don't exceed GPU buffer capacity
		if ( GPUProjectedShadows.Count >= ProjectedShadowBufferSize )
		{
			Denied = ShadowDenial.Full;
			return InvalidShadowIndex;
		}

		var cacheEntry = GetOrCreateCacheEntry( light, isCube: false, flScreenSize );
		if ( cacheEntry is null )
		{
			Denied = ShadowDenial.Budget;
			return InvalidShadowIndex;
		}
		if ( Waits( light, cacheEntry ) )
			return InvalidShadowIndex;

		if ( ReusesLocalMap( light, cacheEntry, out var inFlight ) )
			return AddProjectedShadow( cacheEntry );

		Matrix ScaleBias = Matrix.Identity;
		ScaleBias._numerics[0, 0] = 0.5f;
		ScaleBias._numerics[1, 1] = -0.5f;
		ScaleBias._numerics[0, 3] = 0.5f;
		ScaleBias._numerics[1, 3] = 0.5f;

		var shadowView = LocalView( light, cacheEntry, light.ConeOuter );

		// Static lights, and ones that have kept still, draw their static and settled casters once into a cache that's copied in
		// each update, and only the casters that move are drawn on top
		var faces = 1;
		var staticView = shadowView;
		var staticFaces = StaticFacesThisUpdate( cacheEntry, inFlight );
		if ( staticFaces != 0 && TryToCache( light, cacheEntry, ref staticView, staticFaces ) )
		{
			faces = 2;
			Renderer.RenderShadowView( staticView );
		}

		ToMap( light, cacheEntry, ref shadowView );

		Matrix viewProjection = Renderer.RenderShadowView( shadowView );

		GPUProjectedShadow shadow;
		shadow.WorldToShadowMatrix = ScaleBias * viewProjection.Transpose();
		shadow.ShadowMapTextureIndex = 0; // filled in by ResolveTextureIndices
		shadow.ShadowHardness = cacheEntry.Hardness;
		shadow.InvShadowMapRes = 1.0f / (float)cacheEntry.ShadowMap.Resolution;

		cacheEntry.Projected = shadow;
		MarkLocalMapDrawn( cacheEntry, faces );

		return AddProjectedShadow( cacheEntry );
	}

	uint AddProjectedShadow( LightEntry cacheEntry )
	{
		// The bias as the light has it now, on a map drawn now or kept
		var shadow = cacheEntry.Projected;
		shadow.WorldToShadowMatrix = WithCompareBias( shadow.WorldToShadowMatrix, cacheEntry.Bias );
		shadow.ShadowHardness = cacheEntry.Hardness;
		GPUProjectedShadows.Add( shadow );
		ProjectedShadowMaps.Add( cacheEntry.ShadowMap );
		SpotEntries.Add( cacheEntry );
		UseLocalMap( cacheEntry );
		return (uint)(GPUProjectedShadows.Count - 1);
	}
}
