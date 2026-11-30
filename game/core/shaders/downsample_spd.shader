// downsample_spd: a standalone module, the whole shader for Borealis.Gpu (docs/reference/borealis-standalone-modules.md).
//-------------------------------------------------------------------------------------------------------------------------------------------------------------
// HEADER: DevShader = true;
// HEADER: Description = "FidelityFX SPD style mip chain downsample, six mips a dispatch, for the non-blur methods of downsample_cs.";

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

#include "sbox/pass.slangh"

Mode( Default );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#include "sbox/system.slangh" // This should always be the first include in COMMON

// Same values as downsample_cs, the blur methods aren't supported here
enum DownsampleMethod
{
	Box = 0,
	Max = 3,
	Min = 4,
	MinMax = 5
};

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
//
// Each 128-thread group reduces a 64x64 source tile. A lane owns two 4x4 blocks, so the first two mips
// need no subgroup lane mapping or shared memory. The remaining mips reduce tile-local groupshared data.
// Past six mips the caller dispatches again from the sixth, after making all the tiles visible.
//
//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#if ( PROGRAM == VFX_PROGRAM_CS )
	#include "sbox/view.slangh"

	DynamicCombo( D_DOWNSAMPLE_METHOD, 0..5, Sys( ALL ) );

	// Resolve depth into the first mip as the first dispatch reads it, instead of a pass before: a min/max chain
	DynamicCombo( D_FUSED_DEPTH, 0..1, Sys( ALL ) );
	DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );

#if D_MSAA
	Texture2DMS<float> SourceDepth < Attribute( "SourceDepth" ); >;
#else
	Texture2D<float> SourceDepth < Attribute( "SourceDepth" ); >;
#endif
	RWTexture2D<float2> Mip0Out < Attribute( "Mip0Out" ); >;

	Texture2D<float4> Mip0 < Attribute( "Mip0" ); >;
	RWTexture2D<float4> Mip1 < Attribute( "Mip1" ); >;
	RWTexture2D<float4> Mip2 < Attribute( "Mip2" ); >;
	RWTexture2D<float4> Mip3 < Attribute( "Mip3" ); >;
	RWTexture2D<float4> Mip4 < Attribute( "Mip4" ); >;
	RWTexture2D<float4> Mip5 < Attribute( "Mip5" ); >;
	RWTexture2D<float4> Mip6 < Attribute( "Mip6" ); >;

	int2 SourceSize < Attribute( "SourceSize" ); >;
	int MipCount < Attribute( "MipCount" ); >; // Mips to write, 1..6

	// Ping-ponged so each mip needs one barrier
	#if D_DOWNSAMPLE_METHOD == 5 // MinMax: only R and G are reduced.
		groupshared float2 Lds[2][16][16];

		void StoreLds( uint bank, uint2 p, float4 v ) { Lds[bank][p.y][p.x] = v.xy; }
		float4 LoadLds( uint bank, uint2 p ) { return float4( Lds[bank][p.y][p.x], 0, 1 ); }
	#else
		groupshared float4 Lds[2][16][16];

		void StoreLds( uint bank, uint2 p, float4 v ) { Lds[bank][p.y][p.x] = v; }
		float4 LoadLds( uint bank, uint2 p ) { return Lds[bank][p.y][p.x]; }
	#endif

	float4 Reduce( float4 a, float4 b, float4 c, float4 d )
	{
		if ( D_DOWNSAMPLE_METHOD == DownsampleMethod::Max )
			return float4( max( max( a, b ), max( c, d ) ).rgb, 1 );
		else if ( D_DOWNSAMPLE_METHOD == DownsampleMethod::Min )
			return float4( min( min( a, b ), min( c, d ) ).rgb, 1 );
		else if ( D_DOWNSAMPLE_METHOD == DownsampleMethod::MinMax ) // Min in R, max in G
			return float4( min( min( a.x, b.x ), min( c.x, d.x ) ), max( max( a.y, b.y ), max( c.y, d.y ) ), 0, 1 );
		else
			return ( a + b + c + d ) * 0.25f;
	}

	// Clamped, past the edge only feeds texels outside every mip
	float4 Load( int2 p )
	{
		return max( Mip0.Load( int3( min( p, SourceSize - 1 ), 0 ) ), 0.0f );
	}

	void Store( uint mip, uint2 p, float4 v )
	{
		if ( any( p >= uint2( max( SourceSize >> mip, 1 ) ) ) )
			return;
		switch ( mip )
		{
			case 1: Mip1[p] = v; break;
			case 2: Mip2[p] = v; break;
			case 3: Mip3[p] = v; break;
			case 4: Mip4[p] = v; break;
			case 5: Mip5[p] = v; break;
			case 6: Mip6[p] = v; break;
		}
	}

	// The four source texels for one texel of mip 1. The first dispatch can also copy them to mip 0.
	float4 FirstMip( uint2 p )
	{
		int2 s = int2( p * 2 );
		#if D_FUSED_DEPTH
			float d[4];
			int2 texels[4];
			[unroll]
			for ( uint i = 0; i < 4; i++ )
			{
				texels[i] = s + int2( i & 1, i >> 1 );
				int2 c = int2( g_vViewportOffset ) + min( texels[i], SourceSize - 1 );
				#if D_MSAA
					d[i] = SourceDepth.Load( c, 0 );
				#else
					d[i] = SourceDepth.Load( int3( c, 0 ) );
				#endif
			}

			[unroll]
			for ( uint i = 0; i < 4; i++ )
				if ( all( texels[i] < SourceSize ) )
					Mip0Out[texels[i]] = d[i].xx;

			return Reduce( float4( d[0].xx, 0, 1 ), float4( d[1].xx, 0, 1 ), float4( d[2].xx, 0, 1 ), float4( d[3].xx, 0, 1 ) );
		#else
			return Reduce( Load( s ), Load( s + int2( 1, 0 ) ), Load( s + int2( 0, 1 ) ), Load( s + int2( 1, 1 ) ) );
		#endif
	}

	[numthreads( 128, 1, 1 )]
	[shader( "compute" )] void MainCs( uint2 group : SV_GroupID, uint thread : SV_GroupIndex )
	{
		uint2 p = uint2( thread & 15, thread >> 4 );
		[unroll]
		for ( uint row = 0; row < 2; row++ )
		{
			uint2 p2 = p + uint2( 0, row * 8 );
			uint2 p1 = group * 32 + p2 * 2;
			float4 a = FirstMip( p1 );
			float4 b = FirstMip( p1 + uint2( 1, 0 ) );
			float4 c = FirstMip( p1 + uint2( 0, 1 ) );
			float4 d = FirstMip( p1 + 1 );
			Store( 1, p1, a );
			Store( 1, p1 + uint2( 1, 0 ), b );
			Store( 1, p1 + uint2( 0, 1 ), c );
			Store( 1, p1 + 1, d );
			if ( MipCount >= 2 )
			{
				float4 r = Reduce( a, b, c, d );
				Store( 2, group * 16 + p2, r );
				StoreLds( 0, p2, r );
			}
		}

		// Unrolled so each mip's store and LDS bank are fixed. MipCount is uniform.
		[unroll]
		for ( uint mip = 3; mip <= 6; mip++ )
		{
			if ( mip > (uint)MipCount )
				break;

			GroupMemoryBarrierWithGroupSync();

			uint size = 64 >> mip;
			if ( thread < size * size )
			{
				uint2 outPos = uint2( thread % size, thread / size );
				uint2 inPos = outPos * 2;
				uint bank = ( mip + 1 ) & 1;
				float4 r = Reduce( LoadLds( bank, inPos ), LoadLds( bank, inPos + uint2( 1, 0 ) ),
					LoadLds( bank, inPos + uint2( 0, 1 ) ), LoadLds( bank, inPos + 1 ) );
				Store( mip, group * size + outPos, r );
				StoreLds( mip & 1, outPos, r );
			}
		}
	}

#endif // CS

