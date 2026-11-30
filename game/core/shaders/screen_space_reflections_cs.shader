// screen_space_reflections_cs: a standalone module, the whole shader for Borealis.Gpu (docs/reference/borealis-standalone-modules.md).
// pass's from last frame (common/classes/ForwardNormals.hlsl), as Borealis draws no depth-normals prepass.
//-------------------------------------------------------------------------------------------------------------------------------------------------------------
// HEADER: DevShader = true;
// HEADER: Description = "Cone-traced screen space reflections";

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

#include "sbox/pass.slangh"

Mode( Default );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/view.slangh"
#include "sbox/math.slangh"
#include "sbox/encoding.slangh"

#define PASS_INTERSECT 1
#define PASS_BILATERAL_UPSCALE 2

DynamicCombo( D_PASS, 1..2, Sys( PC ) );
// Whether the opaque pass's normals target (common/classes/ForwardNormals.hlsl) is multisampled, as the view
DynamicCombo( D_MSAA_NORMALS, 0..1, Sys( PC ) );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#if ( PROGRAM == VFX_PROGRAM_CS )
    #include "sbox/classes/forward_normals.slangh"
    #include "sbox/classes/screen_space_trace.slangh"

    int                    PreviousFrameColorIndex < Attribute( "PreviousFrameColorIndex" ); >;
    float                  RoughnessCutoff         < Attribute( "RoughnessCutoff" ); Default( 0.5 ); >;
    RWTexture2D<float4>    OutRadiance             < Attribute( "OutRadiance" ); >;
    Texture2D<uint>        ClassifiedTiles         < Attribute( "ClassifiedTiles" ); >;
    Texture2D<float4>      Radiance                < Attribute( "Radiance" ); >;
    // Low-res surface the upscale weighs its taps against: linear depth, roughness, encoded normal
    Texture2D<float4>      Guide                   < Attribute( "Guide" ); >;
    RWTexture2D<float4>    OutGuide                < Attribute( "OutGuide" ); >;

    // Scale is 1 / ScaleInv; ScaleInv is 1 = full, 2 = half, 4 = quarter.
    float Scale    < Attribute( "Scale" ); Default( 1 ); >;
    float ScaleInv < Attribute( "ScaleInv" ); Default( 1 ); >;

    #define Dimensions g_vViewportSize

    // The full-res pixel a low-res texel stands for, shared by classify, intersect and upscale
    int2 SurfacePixel( int2 vLowRes )
    {
        return min( vLowRes * (int)ScaleInv + (int)ScaleInv / 2, int2( Dimensions ) - 1 );
    }

    //--------------------------------------------------------------------------------------
    // Classified tile list -> pixel coordinate
    //--------------------------------------------------------------------------------------
    uint2 GetDispatchThreadId( uint2 groupId, uint2 groupThreadId )
    {
        #if ( D_PASS == PASS_BILATERAL_UPSCALE )
            // Each classified tile spawns groupsPerTile full-res dispatch groups
            uint groupsPerAxis = max( 1u, (uint)round( ScaleInv ) );
            uint groupsPerTile = groupsPerAxis * groupsPerAxis;
            uint tileListIndex = groupId.x / groupsPerTile;
            uint subGroupIndex = groupId.x - tileListIndex * groupsPerTile;
            uint2 subGroupCoord = uint2( subGroupIndex % groupsPerAxis, subGroupIndex / groupsPerAxis );
        #else
            uint tileListIndex = groupId.x;
            uint groupsPerAxis = 1u;
            uint2 subGroupCoord = 0;
        #endif

        uint width, height;
        ClassifiedTiles.GetDimensions( width, height );
        if ( tileListIndex >= width * height )
            return ~0u; // Past the list: MainCs bounds-checks it away
        uint packedTileCoord = ClassifiedTiles.Load( int3( tileListIndex % width, tileListIndex / width, 0 ) );
        uint2 tileCoord = uint2( packedTileCoord & 0xFFFFu, ( packedTileCoord >> 16u ) & 0xFFFFu );
        return ( tileCoord * groupsPerAxis + subGroupCoord ) * 8u + groupThreadId;
    }

    struct ReflectionSurface
    {
        float Depth;
        float Roughness;
        float3 Normal;
    };

    ReflectionSurface ReadSurface( int2 pixel )
    {
        ReflectionSurface surface = {};
        float depth = Depth::GetNormalized( pixel );
        if ( depth <= 0 )
            return surface;

        float4 previous = SSRHistory::LoadSurface( pixel );
        if ( previous.a < 0.5f || previous.z >= RoughnessCutoff )
            return surface;

        surface.Depth = Depth::Linearize( depth, pixel + 0.5f );
        surface.Roughness = previous.z;
        surface.Normal = Normals::Decode( previous.xy );
        return surface;
    }

    //--------------------------------------------------------------------------------------
    // Intersect: one mirror trace, cone footprint at the hit picks the color mip
    //--------------------------------------------------------------------------------------
    float4 Pass_Intersect( int2 vPixel, ReflectionSurface surface )
    {
        const float flRoughness = surface.Roughness;
        const float3 vNormal = surface.Normal;
        const float3 vPositionWs = Depth::GetWorldPosition( vPixel + 0.5 );
        const bool orthographic = g_matViewToProjection[3].w != 0;
        const float3 vRayWs = orthographic ? g_vCameraDirWs : normalize( vPositionWs - g_vCameraPositionWs );

        float flFade = 1 - smoothstep( RoughnessCutoff * 0.8, RoughnessCutoff, flRoughness );
        if ( dot( vNormal, -vRayWs ) <= 0.01 )
            return 0;

        float3 vReflectionWs = reflect( vRayWs, vNormal );
        TraceResult trace = ScreenSpace::Trace( vPositionWs, vReflectionWs, 128 );
        if ( trace.Confidence <= 0 )
            return 0;

        float flConfidence = trace.Confidence * flFade;
        // Reproject the surface under the hit pixel rather than the ray's own depth
        int2 vHitPixel = int2( trace.HitUv * Dimensions );
        float3 vHitLastFrameSs = Motion::Get( vHitPixel + 0.5 );
        int2 previousTexel;
        if ( !SSRHistory::MatchesDepth( vHitLastFrameSs, previousTexel ) )
            return 0;
        float2 vHitLastFrameUv = vHitLastFrameSs.xy * g_vInvViewportSize;

        Texture2D tColor = Bindless::GetTexture2D( PreviousFrameColorIndex );

        // Lobe ~ roughness * hit distance, stretched by 1/NdotV along the plane of incidence; one isotropic mip tap at the axes' geometric mean
        float flDistPx = length( trace.HitUv * Dimensions - ( vPixel + 0.5 ) );
        float flMip = log2( max( flRoughness * flRoughness * flDistPx * rsqrt( dot( vNormal, -vRayWs ) ), 1 ) );

        // Overbright history is Inf in half float and turns NaN in the upscale and mips; keep it finite
        float3 vColor = tColor.SampleLevel( g_sTrilinearClamp, vHitLastFrameUv, flMip ).rgb;
        vColor = select( isnan( vColor ), 0.0f, min( vColor, 65504.0f ) );

        // Premultiplied so the upscale and mip chain don't blend black misses into hits
        return float4( vColor * flConfidence, flConfidence );
    }

    //--------------------------------------------------------------------------------------
    // Bilateral upscale from the 2x2 nearest low-res texels
    //--------------------------------------------------------------------------------------
    static const float kDepthSharpness = 70.0f;
    static const float kRoughnessSharpness = 4.0f;
    static const float kNormalSharpness = 6.0f;

    float4 Pass_BilateralUpscale( uint2 pixel_coordinate )
    {
        // Match the representative pixel selected by SurfacePixel, including even downsample factors.
        float2 lowCoord = ( float2(pixel_coordinate) - (int)ScaleInv / 2 ) * Scale;
        int2 baseCoord = (int2)floor(lowCoord);
        float2 fractional = lowCoord - float2(baseCoord);

        const ReflectionSurface center = ReadSurface( int2( pixel_coordinate ) );
        if ( center.Depth <= 0 )
            return 0;

        float4 accum = 0.0f;
        float accumWeight = 0.0f;

        uint width, height;
        Radiance.GetDimensions( width, height );
        int2 ssrMax = int2( width, height ) - 1;

        [unroll]
        for (int dy = 0; dy <= 1; ++dy)
        {
            int sampleY = clamp( baseCoord.y + dy, 0, ssrMax.y );

            [unroll]
            for (int dx = 0; dx <= 1; ++dx)
            {
                int sampleX = clamp( baseCoord.x + dx, 0, ssrMax.x );

                float2 bilinear = lerp( 1 - fractional, fractional, float2(dx, dy) );
                float spatialWeight = bilinear.x * bilinear.y;

                float4 lowRadiance = Radiance.Load( int3( sampleX, sampleY, 0 ) );
                float4 guide = Guide.Load( int3( sampleX, sampleY, 0 ) );
                if ( guide.x <= 0 )
                    continue;

                float depthWeight = exp(-abs(center.Depth - guide.x) / max(center.Depth, 1e-4f) * kDepthSharpness);
                float roughWeight = exp(-abs(center.Roughness - guide.y) * kRoughnessSharpness);
                float normalWeight = pow(saturate(dot(center.Normal, DecodeNormal2D(guide.zw))), kNormalSharpness);

                float weight = spatialWeight * depthWeight * roughWeight * normalWeight;

                accum += lowRadiance * weight;
                accumWeight += weight;
            }
        }

        return accumWeight > 1e-6f ? accum / accumWeight : 0;
    }

    //--------------------------------------------------------------------------------------

    [numthreads(8, 8, 1)]
    [shader( "compute" )] void MainCs( uint2 groupThreadID : SV_GroupThreadID, uint2 groupID : SV_GroupID )
    {
        uint2 vDispatch = GetDispatchThreadId( groupID, groupThreadID );
        uint width, height;
        OutRadiance.GetDimensions( width, height );
        if ( any( vDispatch >= uint2( width, height ) ) )
            return;

        #if ( D_PASS == PASS_INTERSECT )
            const int2 pixel = SurfacePixel( int2( vDispatch ) );
            const ReflectionSurface surface = ReadSurface( pixel );
            OutGuide[vDispatch] = surface.Depth > 0
                ? float4( surface.Depth, surface.Roughness, EncodeNormal2D( surface.Normal ) ) : 0.0f;
            OutRadiance[vDispatch] = surface.Depth > 0 ? Pass_Intersect( pixel, surface ) : 0.0f;
        #else
            if ( any( vDispatch >= uint2( Dimensions ) ) )
                return;
            OutRadiance[vDispatch] = Pass_BilateralUpscale( vDispatch );
        #endif
    }

#endif // CS

