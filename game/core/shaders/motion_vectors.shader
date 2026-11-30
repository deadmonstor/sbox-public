// motion_vectors: a standalone module, the whole shader for Borealis.Gpu (docs/reference/borealis-standalone-modules.md).
//-------------------------------------------------------------------------------------------------------------------------------------------------------------
// HEADER: DevShader = true;
// HEADER: Description = "Reconstructs static motion vectors from depth buffer and previous frame matrices";

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Default );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#include "sbox/system.slangh"
#include "sbox/view.slangh"
#include "sbox/shading.slangh"

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#if ( PROGRAM == VFX_PROGRAM_VS )
struct VS_INPUT
{
	float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
	float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct VS_OUTPUT
{
	float4 vPositionPs : SV_Position;
};

[shader( "vertex" )] VS_OUTPUT MainVs( VS_INPUT i )
{
	VS_OUTPUT o;
	o.vPositionPs = float4( i.vPositionOs.xyz, 1.0 );
	return o;
}

#endif // VS

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#if ( PROGRAM == VFX_PROGRAM_PS )
RenderState( DepthWriteEnable, false );
RenderState( DepthEnable, false );

#include "sbox/classes/depth.slangh"
#include "sbox/classes/motion.slangh"

Texture2D<float> MotionOverlayDepth < Attribute( "MotionOverlayDepth" ); SrgbRead( false ); >;
bool HasMotionOverlayDepth < Attribute( "HasMotionOverlayDepth" ); >;

[shader( "pixel" )] float4 MainPs( float4 vPositionSs : SV_Position ) : SV_Target0
{
	float2 pixel = vPositionSs.xy - g_vViewportOffset;
	float2 vMotionVector = HasMotionOverlayDepth && MotionOverlayDepth.Load( int3( vPositionSs.xy, 0 ) ) > 0.0f
		? g_vPerViewConstantExtraData0.xy
		: Motion::Get( pixel ).xy - pixel;
	return float4( vMotionVector, Depth::Get( pixel ), 0.0 );
}

#endif // PS

