// depthresolve: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Resolves a depth copy from one texture to another, doesnt care about dest format.";

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"

struct VS_INPUT
{
	float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
	float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct VS_OUTPUT
{
	float4 vPositionPs : SV_Position;
	float2 vTexCoord : TEXCOORD0;
};

[shader( "vertex" )] VS_OUTPUT MainVs( VS_INPUT i )
{
	VS_OUTPUT o;
	o.vPositionPs = float4( i.vPositionOs.xyz, 1.0 );
	o.vTexCoord = i.vTexCoord;
	return o;
}


#include "sbox/view.slangh"
#define floatx float


#if D_MSAA
	Texture2DMS<float>  g_tSourceDepth  < Attribute( "SourceDepth" ); >;
#else
	Texture2D<float>  g_tSourceDepth  < Attribute( "SourceDepth" ); >;
#endif

	float4 QuarterDepthSourceViewport < Attribute( "QuarterDepthSourceViewport" ); Default4( 0.0f, 0.0f, 0.0f, 0.0f ); >;
	float2 OutputToSourceScale < Attribute( "OutputToSourceScale" ); Default2( 1.0f, 1.0f ); >;

	// Upscale after the colour pass: preserve RGB, and restore coverage only for stacked cameras.
	#if D_UPSCALE == 2
	Texture2D<float4> SourceColor < Attribute( "SourceColor" ); SrgbRead( false ); >;
	float2 SourceJitter < Attribute( "SourceJitter" ); >;
	SamplerState CoverageSampler < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;
	RenderState( ColorWriteEnable0, A );
	RenderState( BlendEnable, false );
	#elif D_UPSCALE
	RenderState( ColorWriteEnable0, false );
	#endif

	struct PS_OUTPUT
	{
		float depth : SV_Depth;
		#if D_UPSCALE == 2
		float4 color : SV_Target0;
		#endif
	};

	[shader( "pixel" )] PS_OUTPUT MainPs( float4 vPositionPs : SV_Position, float2 vTexCoord : TEXCOORD0 )
	{
		DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );
		DynamicCombo( D_UPSCALE, 0..2, Sys( ALL ) );

		#if D_UPSCALE
		uint sourceWidth, sourceHeight;
		#if D_MSAA
		uint sampleCount;
		g_tSourceDepth.GetDimensions( sourceWidth, sourceHeight, sampleCount );
		#else
		g_tSourceDepth.GetDimensions( sourceWidth, sourceHeight );
		#endif
		uint2 sourceCoord = min( uint2( (vPositionPs.xy - g_vViewportOffset.xy) * OutputToSourceScale ), uint2( sourceWidth - 1, sourceHeight - 1 ) );
		#else
		uint2 sourceCoord = QuarterDepthSourceViewport.z > 0
			? uint2( QuarterDepthSourceViewport.xy + vPositionPs.xy * g_vInvViewportSize * QuarterDepthSourceViewport.zw )
			: uint2( vPositionPs.xy );
		#endif

		floatx result;
		#if D_MSAA
		#if D_UPSCALE
		result = 0.0f;
		for ( uint sample = 0; sample < sampleCount; sample++ )
			result = max( result, g_tSourceDepth.Load( sourceCoord, sample ).r );
		#else
		result = g_tSourceDepth.Load( sourceCoord, 0 ).r;
		#endif
		#else
		result = g_tSourceDepth.Load( int3( sourceCoord, 0 ) ).r;
		#endif
 
		PS_OUTPUT o;
		o.depth = result;
		#if D_UPSCALE == 2
		// The scene projection displaced coverage by SourceJitter render pixels.
		float2 uv = vTexCoord + SourceJitter / float2( sourceWidth, sourceHeight );
		o.color = SourceColor.SampleLevel( CoverageSampler, uv, 0 );
		#endif
		return o;
	}

