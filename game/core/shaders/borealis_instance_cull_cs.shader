// borealis_instance_cull_cs: a standalone module, the whole shader for Borealis.Gpu (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Borealis: culls a Graphics.DrawModelInstanced draw's instances against its view";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#if ( PROGRAM == VFX_PROGRAM_CS )
// One TransformBufferData_t: rows of a 3x4 matrix, then alpha, tint, vertex cache offset and blend weight count
struct InstanceCullTransform
{
	float4 Row0;
	float4 Row1;
	float4 Row2;
	uint4 Extra;
};

// The draw's transforms from CullFirst, CullCount of them; the kept ones are written in order from CullKeptFirst
StructuredBuffer<InstanceCullTransform> CullTransforms < Attribute( "CullTransforms" ); >;
RWStructuredBuffer<InstanceCullTransform> CullKept < Attribute( "CullKept" ); >;
// Per-instance rank (+1, zero for culled), followed by per-block counts/offsets for a large draw.
RWByteAddressBuffer CullScratch < Attribute( "CullScratch" ); >;

// Its indirect commands (five 32-bit values each) from byte CullArgumentsOffset: each one's instance count is set to the kept count
RWByteAddressBuffer CullArguments < Attribute( "CullArguments" ); >;

float CullFirst < Attribute( "CullFirst" ); >;
float CullCount < Attribute( "CullCount" ); >;
float CullKeptFirst < Attribute( "CullKeptFirst" ); >;
float CullArgumentsOffset < Attribute( "CullArgumentsOffset" ); >;
float CullCommands < Attribute( "CullCommands" ); >;
uint CullScratchOffset < Attribute( "CullScratchOffset" ); >;
uint CullBlockCount < Attribute( "CullBlockCount" ); >;
DynamicCombo( D_CULL_PASS, 0..2, Sys( ALL ) );

// The model's bounds in its own space, centre and extents
float3 CullBoundsCenter < Attribute( "CullBoundsCenter" ); >;
float3 CullBoundsExtents < Attribute( "CullBoundsExtents" ); >;

// The view's side planes (left, right, bottom, top), unnormalized: a box is outside one when all of it is behind it
float4 CullPlane0 < Attribute( "CullPlane0" ); >;
float4 CullPlane1 < Attribute( "CullPlane1" ); >;
float4 CullPlane2 < Attribute( "CullPlane2" ); >;
float4 CullPlane3 < Attribute( "CullPlane3" ); >;

bool Outside( float4 plane, float3 center, float3 extents )
{
	return dot( plane.xyz, center ) + plane.w + dot( extents, abs( plane.xyz ) ) < 0;
}

// The instance's bounds as a world box (the model's box transformed, as RenderWorld bounds an object), tested as the view
// tests objects
bool Visible( InstanceCullTransform t )
{
	float3x3 m = float3x3( t.Row0.xyz, t.Row1.xyz, t.Row2.xyz );
	float3 center = mul( m, CullBoundsCenter ) + float3( t.Row0.w, t.Row1.w, t.Row2.w );
	float3 extents = mul( abs( m ), CullBoundsExtents );
	return !Outside( CullPlane0, center, extents ) && !Outside( CullPlane1, center, extents )
		&& !Outside( CullPlane2, center, extents ) && !Outside( CullPlane3, center, extents );
}

#define CULL_GROUP 128
groupshared uint g_Scan[CULL_GROUP];
groupshared uint g_Total;

uint ExclusiveScan( uint lane, uint value, out uint total )
{
	g_Scan[lane] = value;
	GroupMemoryBarrierWithGroupSync();
	for ( uint stride = 1; stride < CULL_GROUP; stride <<= 1 )
	{
		uint at = ( lane + 1 ) * stride * 2 - 1;
		if ( at < CULL_GROUP )
			g_Scan[at] += g_Scan[at - stride];
		GroupMemoryBarrierWithGroupSync();
	}
	if ( lane == 0 )
	{
		g_Total = g_Scan[CULL_GROUP - 1];
		g_Scan[CULL_GROUP - 1] = 0;
	}
	GroupMemoryBarrierWithGroupSync();
	for ( uint stride = CULL_GROUP / 2; stride != 0; stride >>= 1 )
	{
		uint at = ( lane + 1 ) * stride * 2 - 1;
		if ( at < CULL_GROUP )
		{
			uint left = g_Scan[at - stride];
			g_Scan[at - stride] = g_Scan[at];
			g_Scan[at] += left;
		}
		GroupMemoryBarrierWithGroupSync();
	}
	total = g_Total;
	uint rank = g_Scan[lane];
	GroupMemoryBarrierWithGroupSync();
	return rank;
}

void WriteInstanceCounts( uint lane, uint count )
{
	uint commands = (uint)CullCommands;
	uint offset = (uint)CullArgumentsOffset;
	for ( uint c = lane; c < commands; c += CULL_GROUP )
		CullArguments.Store( offset + c * 20 + 4, count );
}

[numthreads( CULL_GROUP, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 group : SV_GroupID, uint lane : SV_GroupIndex )
{
	uint count = (uint)CullCount;
	uint item = group.x * CULL_GROUP + lane;
	uint blockOffset = CullScratchOffset + count * 4;

#if D_CULL_PASS == 0
	InstanceCullTransform transform = {};
	bool keep = false;
	if ( item < count )
	{
		transform = CullTransforms[(uint)CullFirst + item];
		keep = Visible( transform );
	}
	uint kept;
	uint rank = ExclusiveScan( lane, keep ? 1u : 0u, kept );
	if ( CullBlockCount == 1 )
	{
		if ( keep )
			CullKept[(uint)CullKeptFirst + rank] = transform;
		WriteInstanceCounts( lane, kept );
	}
	else
	{
		if ( item < count )
			CullScratch.Store( CullScratchOffset + item * 4, keep ? rank + 1 : 0 );
		if ( lane == 0 )
			CullScratch.Store( blockOffset + group.x * 4, kept );
	}
#elif D_CULL_PASS == 1
	uint kept = 0;
	for ( uint first = 0; first < CullBlockCount; first += CULL_GROUP )
	{
		uint block = first + lane;
		uint value = block < CullBlockCount ? CullScratch.Load( blockOffset + block * 4 ) : 0;
		uint total;
		uint offset = ExclusiveScan( lane, value, total );
		if ( block < CullBlockCount )
			CullScratch.Store( blockOffset + block * 4, kept + offset );
		kept += total;
	}
	WriteInstanceCounts( lane, kept );
#else
	if ( item >= count )
		return;
	uint rank = CullScratch.Load( CullScratchOffset + item * 4 );
	if ( rank == 0 )
		return;
	uint first = CullScratch.Load( blockOffset + group.x * 4 );
	CullKept[(uint)CullKeptFirst + first + rank - 1] = CullTransforms[(uint)CullFirst + item];
#endif
}

#endif // CS
