// HEADER: DevShader = true;
// HEADER: Description = "Builds the whole auto-exposure histogram from one HDR image";
#include "sbox/pass.slangh"
Mode( Default );
#include "sbox/system.slangh"

#if ( PROGRAM == VFX_PROGRAM_CS )
Texture2D<float4> ColorBuffer < Attribute( "ColorBuffer" ); SrgbRead( true ); >;
RWByteAddressBuffer Histogram < Attribute( "Histogram" ); >;
float4 MeterRect < Attribute( "MeterRect" ); >; // First pixel, sampled width and height
float4 MeterInfo < Attribute( "MeterInfo" ); >; // Pixel step, bucket count, log luminance, red-only MSAA parity
float4 Edge0 < Attribute( "Edge0" ); >;
float4 Edge1 < Attribute( "Edge1" ); >;
float4 Edge2 < Attribute( "Edge2" ); >;
float4 Edge3 < Attribute( "Edge3" ); >;
float LastEdge < Attribute( "LastEdge" ); >;

groupshared float s_Edges[17];
groupshared uint s_Bins[16];

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint3 thread : SV_DispatchThreadID, uint lane : SV_GroupIndex )
{
	if ( lane < 16 )
	{
		float4 edges = lane < 4 ? Edge0 : lane < 8 ? Edge1 : lane < 12 ? Edge2 : Edge3;
		s_Edges[lane] = edges[lane & 3];
		s_Bins[lane] = 0;
	}
	if ( lane == 16 ) s_Edges[16] = LastEdge;
	GroupMemoryBarrierWithGroupSync();

	uint nBins = uint( MeterInfo.y );
	if ( all( thread.xy < uint2( MeterRect.zw ) ) )
	{
		int2 pixel = int2( MeterRect.xy ) + int2( thread.xy ) * int( MeterInfo.x );
		float3 color = ColorBuffer.Load( int3( pixel, 0 ) ).rgb;
		float luminance = dot( MeterInfo.w != 0.0 ? color.rrr : color, float3( 0.2125, 0.7154, 0.0721 ) );
		bool count = isfinite( luminance ) && ( MeterInfo.z == 0.0 || luminance != 0.0 );
		if ( count )
		{
			if ( MeterInfo.z != 0.0 ) luminance = log2( max( luminance, 0.0001 ) );
			uint lo = 0, hi = nBins;
			while ( lo < hi )
			{
				uint mid = ( lo + hi ) / 2;
				if ( s_Edges[mid + 1] < luminance ) lo = mid + 1;
				else hi = mid;
			}
			// The parity raster path accepts both endpoints of every bucket.
			for ( uint bin = lo; bin < nBins && s_Edges[bin] <= luminance; bin++ )
				InterlockedAdd( s_Bins[bin], 1 );
		}
	}
	GroupMemoryBarrierWithGroupSync();
	if ( lane < nBins && s_Bins[lane] != 0 ) Histogram.InterlockedAdd( lane * 4, s_Bins[lane] );
}
#endif
