// borealis_ids_normals_cs: a standalone module, the whole shader for Borealis.Gpu (docs/reference/borealis-standalone-modules.md). It
// draws only with -ids-normals or for a frame that reads object motion (docs/reference/borealis-gpu-driven.md, "Normals from the
// ids", "Object motion from the ids").
//-------------------------------------------------------------------------------------------------------------------------------------------------------------
// HEADER: DevShader = true;
// HEADER: Description = "Borealis normals from the visibility ids: each pixel's triangle, found from its id's instance record and first corner, and that triangle's normal, for ambient occlusion.";

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

#include "sbox/pass.slangh"

Mode( Default );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#include "sbox/system.slangh" // This should always be the first include in COMMON

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#if ( PROGRAM == VFX_PROGRAM_CS )
#include "sbox/view.slangh"
#include "sbox/transform.slangh"
#include "sbox/gpu_driven.slangh"

DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );

// What the frame asked for: the normals (-ids-normals), the object motion (a frame that reads Motion::Get), or both
DynamicCombo( D_IDS_NORMALS, 0..1, Sys( ALL ) );
DynamicCombo( D_OBJECT_MOTION, 0..1, Sys( ALL ) );

DynamicCombo( D_IDS_SORT_CALLS, 0..1, Sys( ALL ) );

// The view's ids (vertex bit + 1, instance record: BorealisGpuDrivenIds) and depth, read at sample 0, which the depth
// chain's first mip holds. The ids' format is unknown, as the mark's, so either ids target's view matches
#if D_MSAA
	[format( "unknown" )] Texture2DMS<uint2> g_tIds < Attribute( "BorealisIds" ); >;
	Texture2DMS<float> g_tDepth < Attribute( "BorealisIdsDepth" ); >;
#else
	[format( "unknown" )] Texture2D<uint2> g_tIds < Attribute( "BorealisIds" ); >;
	Texture2D<float> g_tDepth < Attribute( "BorealisIdsDepth" ); >;
#endif

// The calls that drew the ids this frame (BackendDevice.VisibilityView.IdsCalls): 16 bytes each, the frame chunk's bindless
// slot, the first instance record and how many, and where their fragment words are as g_nBorealisVertexBases names them;
// zeros past the last
#if D_IDS_SORT_CALLS
RWByteAddressBuffer g_Calls < Attribute( "BorealisIdsCalls" ); >;
#else
ByteAddressBuffer g_Calls < Attribute( "BorealisIdsCalls" ); >;
#endif
bool g_bIdsCallsSorted < Attribute( "BorealisIdsCallsSorted" ); >;

// The normals, a texel per pixel of the viewport: the world-space normal of the pixel's triangle, facing the camera, and 1;
// zeros where the pixel has none (no id, no table, or a triangle that isn't at its depth)
#if D_IDS_NORMALS
	RWTexture2D<float4> g_Out < Attribute( "BorealisIdsNormalsOut" ); >;
#endif

// Object motion, a texel per pixel of the viewport (ObjectMotion), and last frame's transforms (TransformBuffer.Previous)
#if D_OBJECT_MOTION
	RWTexture2D<float4> g_OutMotion < Attribute( "BorealisObjectMotionOut" ); >;
	StructuredBuffer< TransformBufferData_t > g_PrevTransformData < Attribute( "BorealisPrevTransformBuffer" ); >;
#endif

// Sample 0's depth as the ids call that wrote each pixel's id left it, at the ids target's size (VisibilityView.OwnerDepth):
// Written in the ID mark pass. A later depth draw without IDs changes the winning depth, so the old ID is not its owner.
#if D_OBJECT_MOTION
	RWTexture2D<float> g_OwnerDepth < Attribute( "BorealisIdsOwner" ); >;
#endif

// Constants: the float members are g_n-named too, as the backend's checker reads one prefix
cbuffer BorealisIdsNormals_t
{
	uint g_nIdsWidth;			// the viewport's size: the threads and the texels written
	uint g_nIdsHeight;
	uint g_nIdsOffsetX;			// its corner in the ids and depth targets
	uint g_nIdsOffsetY;
	uint g_nIdsCorners;			// bindless slot of the corner runs (Meshlets.MeshletStore.CornerSlotCovering), a run per draw record; None for none
	uint g_nIdsCalls;			// calls in g_Calls at most
	uint g_nIdsOwner;			// 1: g_OwnerDepth holds this frame's owners, object motion only where the depth is still theirs; 0: no object motion
	uint g_nIdsPad1;
	float4 g_nIdsSample;		// the depth range the view draws into (its minimum and maximum), and sample 0's place in its pixel
	float4 g_nIdsWorldX;		// clip to world: x, y, z, w = dot( row, clip ), clip y up (before the vertex shaders negate it)
	float4 g_nIdsWorldY;
	float4 g_nIdsWorldZ;
	float4 g_nIdsWorldW;
};

static const uint None = 0xffffffffu;

// A first corner's triangles tried at most: the rest of a fan is left to depth
static const uint MaxCandidates = 16;

// One index of a draw, from its index page (16 or 32 bits)
uint LoadIndex( ByteAddressBuffer page, uint nIndex, bool b32 )
{
	if ( b32 )
		return page.Load( nIndex * 4 );

	uint nWord = page.Load( ( nIndex * 2 ) & ~3u );
	return ( nIndex & 1 ) != 0 ? nWord >> 16 : nWord & 0xffff;
}

float3 ClipToWorld( float2 vNdc, float flZ )
{
	float4 vClip = float4( vNdc, flZ, 1.0 );
	float4 vWorld = float4( dot( g_nIdsWorldX, vClip ), dot( g_nIdsWorldY, vClip ), dot( g_nIdsWorldZ, vClip ), dot( g_nIdsWorldW, vClip ) );
	return vWorld.xyz / vWorld.w;
}

// A world point in the space of an affine object to world transform: the cofactors are the inverse's columns
float3 WorldToObject( float3x4 m, float3 vPoint )
{
	float3x3 r = (float3x3)m;
	float3 d = vPoint - float3( m[0].w, m[1].w, m[2].w );
	float3 c0 = cross( r[1], r[2] ), c1 = cross( r[2], r[0] ), c2 = cross( r[0], r[1] );
	return ( c0 * d.x + c1 * d.y + c2 * d.z ) / dot( r[0], c0 );
}

// Where the pixel's point was last frame less where it is, in world space, and 1; zeros where its object's last frame isn't
// known, which Motion::Get leaves to the camera's motion. The point goes into object space (or the bind pose) by this frame's
// transform (or its first vertex's bones, blended as skinning blends them) and out by last frame's. A kept rigid slot holds
// the frame it got its owner in m_nVertexCacheOffset, the same in both buffers while it's the same object; a skinned base
// entry holds its mesh's base slot last frame plus 1 in Row2.w (TransformBuffer)
#if D_OBJECT_MOTION
float4 ObjectMotion( TransformBufferData_t current, uint2 vInstance, uint nVertex, float3 vPoint )
{
	uint nWeights = current.m_nBlendWeightCount;
	if ( nWeights == 0 )
	{
		// Last frame's buffer may be smaller: a slot past it is new this frame
		uint nSlots, nStride;
		g_PrevTransformData.GetDimensions( nSlots, nStride );
		TransformBufferData_t previous = g_PrevTransformData[ min( vInstance.x, nSlots - 1 ) ];
		if ( vInstance.x >= nSlots || current.m_nVertexCacheOffset == 0 || previous.m_nVertexCacheOffset != current.m_nVertexCacheOffset || previous.m_nBlendWeightCount != 0 )
			return 0;

		return float4( mul( previous.transform, float4( WorldToObject( current.transform, vPoint ), 1.0 ) ) - vPoint, 1.0 );
	}

	uint nPrevious = uint( current.transform[2].w ) - 1;
	if ( nPrevious == None || nVertex == None )
		return 0;

	// BLENDINDICES (usage 2) and BLENDWEIGHT (usage 1); one weight is all the first bone's. This frame's blend takes the
	// point to the bind pose; last frame's bones each move it and are blended as points (the same, as the blend is linear),
	// so only one bone's transform is held at a time
	uint4 vDraw = BorealisGpuDrivenDraw( vInstance.y );
	uint4 vBones = BorealisGpuDrivenFetch( vDraw.x, 32, nVertex, false );
	float4 vWeights = nWeights == 1 ? float4( 1, 0, 0, 0 ) : asfloat( BorealisGpuDrivenFetch( vDraw.x, 16, nVertex, true ) );
	uint nBones = min( nWeights, 4u );
	float3x4 matCurrent = 0;
	[loop]
	for ( uint k = 0; k < nBones; k++ )
		matCurrent += vWeights[k] * g_TransformData[ vInstance.x + 2 + vBones[k] ].transform;

	float4 vBind = float4( WorldToObject( matCurrent, vPoint ), 1.0 );
	float3 vPrevious = 0;
	[loop]
	for ( uint k = 0; k < nBones; k++ )
		vPrevious += vWeights[k] * mul( g_PrevTransformData[ nPrevious + 2 + vBones[k] ].transform, vBind );

	return float4( vPrevious - vPoint, 1.0 );
}
#endif

// The pixel's object motion, which Resolve finds once it knows the pixel's object, and whether the id's object is the one
// at the pixel's depth (g_OwnerDepth)
static float4 s_vMotion;
static bool s_bOwner;

// Once sorted by (chunk, first instance), the last range starting at or before this ID is its only possible owner.
uint4 FindCall( uint chunk, uint instance )
{
	uint4 first = g_Calls.Load4( 0 );
	if ( first.x == chunk && instance - first.y < first.z )
		return first;
	if ( first.z == 0 )
		return 0;

	if ( g_bIdsCallsSorted )
	{
		uint lo = 1, hi = g_nIdsCalls;
		uint4 found = 0;
		while ( lo < hi )
		{
			uint mid = ( lo + hi ) / 2;
			uint4 entry = g_Calls.Load4( mid * 16 );
			if ( entry.z != 0 && ( entry.x < chunk || ( entry.x == chunk && entry.y <= instance ) ) )
			{
				found = entry;
				lo = mid + 1;
			}
			else
				hi = mid;
		}
		if ( found.x == chunk && instance - found.y < found.z )
			return found;
		return 0;
	}

	// Preserve the resolve while the optional sort variant is being compiled.
	for ( uint k = 1; k < g_nIdsCalls; k++ )
	{
		uint4 entry = g_Calls.Load4( k * 16 );
		if ( entry.z == 0 )
			break;
		if ( entry.x == chunk && instance - entry.y < entry.z )
			return entry;
	}
	return 0;
}

// The normal of the pixel's triangle and 1, or zeros. The id names its instance record (in a call's region of a frame chunk)
// and its triangle's first corner: the call's fragment words give the vertex, the draw record its range, the range's
// first-corner table its triangles, and of those the one sample 0's ray meets at its depth is the pixel's
float4 Resolve( uint2 vPixel, uint2 vId, float flDepth )
{
	if ( vId.x == 0 || vId.y == 0 || vId.y == None )
		return 0;

	uint nChunk = vId.y >> 22;
	uint nInstance = vId.y & 0x3fffff;
	uint4 vCall = FindCall( nChunk, nInstance );
	if ( vCall.z == 0 )
		return 0;

	// The instance record (transform slot, draw record) and its vertex base; skinned transforms move their vertices off the
	// bind pose this reads, so they're left to depth
	ByteAddressBuffer chunk = g_bindless_VertexBuffers[ NonUniformResourceIndex( nChunk ) ];
	uint2 vInstance = chunk.Load2( nInstance * 8 );
	vInstance.x &= 0xffffffu; // the top byte is a LOD fade's (sbox/lod_fade.slangh)
	uint nBase = chunk.Load( vCall.w + nInstance * 4 );
	uint nVertex = nBase == None ? None : ( vId.x - 1 ) - nBase;

	// Sample 0's ray, from the near plane (reverse-Z: 1) to its depth, in the view's depth range
	float2 vSample = ( float2( vPixel ) + g_nIdsSample.zw ) / float2( g_nIdsWidth, g_nIdsHeight );
	float2 vNdc = float2( vSample.x * 2.0 - 1.0, 1.0 - vSample.y * 2.0 );
	float flZ = ( flDepth - g_nIdsSample.x ) / max( g_nIdsSample.y - g_nIdsSample.x, 1e-6 );
	#if D_OBJECT_MOTION
		if ( s_bOwner )
			s_vMotion = ObjectMotion( g_TransformData[ vInstance.x ], vInstance, nVertex, ClipToWorld( vNdc, flZ ) );
	#endif
	if ( !D_IDS_NORMALS || nVertex == None || g_nIdsCorners == None || g_TransformData[ vInstance.x ].m_nBlendWeightCount > 0 )
		return 0;

	// The draw: geometry record and flags, then first index, index count, base vertex and index page
	uint4 vDraw = BorealisGpuDrivenDraw( vInstance.y );
	uint4 vRange = g_bindless_VertexBuffers[ g_nBorealisDraws ].Load4( vInstance.y * 32 + 16 );

	// The high bit of the data slot selects sparse keys; compaction still uses the corner bounds, not the table.
	uint4 vCorners = g_bindless_VertexBuffers[ g_nIdsCorners ].Load4( vInstance.y * 16 );
	uint nValue = nVertex - vRange.z - vCorners.z;
	if ( vCorners.x == 0 || nValue >= vCorners.w )
		return 0;

	ByteAddressBuffer data = g_bindless_VertexBuffers[ NonUniformResourceIndex( ( vCorners.x & 0x7fffffffu ) - 1 ) ];
	uint nOffsetsAt = vCorners.y, nCount = vCorners.w;
	if ( ( vCorners.x & 0x80000000u ) != 0 )
	{
		nCount = data.Load( vCorners.y );
		uint key = nVertex - vRange.z;
		uint lo = 0, hi = nCount;
		uint nKeysAt = vCorners.y + 4;
		while ( lo < hi )
		{
			uint mid = ( lo + hi ) / 2;
			if ( data.Load( nKeysAt + mid * 4 ) < key )
				lo = mid + 1;
			else
				hi = mid;
		}
		if ( lo == nCount || data.Load( nKeysAt + lo * 4 ) != key )
			return 0;
		nValue = lo;
		nOffsetsAt = nKeysAt + nCount * 4;
	}
	uint2 vRun = data.Load2( nOffsetsAt + nValue * 4 );
	uint nTrianglesAt = nOffsetsAt + ( nCount + 1 ) * 4;

	float3 vNear = ClipToWorld( vNdc, 1.0 );
	float3 vRay = ClipToWorld( vNdc, flZ ) - vNear;

	ByteAddressBuffer page = g_bindless_VertexBuffers[ NonUniformResourceIndex( vRange.w ) ];
	bool b32 = ( vDraw.w & 2 ) != 0;
	float3x4 matObjectToWorld = g_TransformData[ vInstance.x ].transform;

	// The triangle the ray meets nearest its depth (1 along it), within its edges
	float flBest = 2e-3;
	float3 vBest = 0;
	uint nEnd = min( vRun.y, vRun.x + MaxCandidates );
	for ( uint k = vRun.x; k < nEnd; k++ )
	{
		uint nFirst = vRange.x + data.Load( nTrianglesAt + k * 4 ) * 3;
		float3 p[3];
		[unroll]
		for ( uint c = 0; c < 3; c++ )
		{
			float3 vPositionOs = asfloat( BorealisGpuDrivenFetch( vDraw.x, 0, vRange.z + LoadIndex( page, nFirst + c, b32 ), true ).xyz );
			p[c] = mul( matObjectToWorld, float4( vPositionOs, 1.0 ) );
		}

		float3 e1 = p[1] - p[0];
		float3 e2 = p[2] - p[0];
		float3 h = cross( vRay, e2 );
		float a = dot( e1, h );
		if ( abs( a ) < 1e-20 )
			continue;

		float f = 1.0 / a;
		float3 s = vNear - p[0];
		float u = f * dot( s, h );
		float3 q = cross( s, e1 );
		float v = f * dot( vRay, q );
		float t = f * dot( e2, q );
		float flOutside = max( max( -u, -v ), u + v - 1.0 );
		float flMiss = abs( t - 1.0 );
		if ( flOutside < 1e-3 && flMiss < flBest )
		{
			flBest = flMiss;
			vBest = cross( e1, e2 );
		}
	}

	if ( all( vBest == 0 ) )
		return 0;

	float3 vNormal = normalize( vBest );
	return float4( dot( vNormal, vRay ) > 0 ? -vNormal : vNormal, 1.0 );
}

#if D_IDS_SORT_CALLS
// One range per lane. Ranking in the shared copy avoids a series of barriers or a reordering data race.
groupshared uint4 s_Calls[16];

[numthreads( 16, 1, 1 )]
[shader( "compute" )] void MainCs( uint lane : SV_GroupIndex )
{
	uint4 entry = 0;
	if ( lane < g_nIdsCalls )
		entry = g_Calls.Load4( lane * 16 );
	s_Calls[lane] = entry;
	GroupMemoryBarrierWithGroupSync();

	uint rank = 0;
	for ( uint at = 0; at < g_nIdsCalls; at++ )
	{
		uint4 other = s_Calls[at];
		bool earlier = other.z != 0
			? entry.z == 0 || other.x < entry.x || ( other.x == entry.x && ( other.y < entry.y || ( other.y == entry.y && at < lane ) ) )
			: entry.z == 0 && at < lane;
		rank += earlier ? 1 : 0;
	}
	if ( lane < g_nIdsCalls )
		g_Calls.Store4( rank * 16, entry );
}
#else
[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
{
	if ( vThreadId.x >= g_nIdsWidth || vThreadId.y >= g_nIdsHeight )
		return;

	int2 vAt = int2( vThreadId.xy + uint2( g_nIdsOffsetX, g_nIdsOffsetY ) );
	#if D_MSAA
		uint2 vId = g_tIds.Load( vAt, 0 );
		float flDepth = g_tDepth.Load( vAt, 0 );
	#else
		uint2 vId = g_tIds.Load( int3( vAt, 0 ) );
		float flDepth = g_tDepth.Load( int3( vAt, 0 ) );
	#endif

	s_vMotion = 0;
	#if D_OBJECT_MOTION
		s_bOwner = g_nIdsOwner != 0 && g_OwnerDepth[vAt] == flDepth;
	#endif
	float4 vNormal = Resolve( vThreadId.xy, vId, flDepth );
	#if D_IDS_NORMALS
		g_Out[vThreadId.xy] = vNormal;
	#endif
	#if D_OBJECT_MOTION
		g_OutMotion[vThreadId.xy] = s_vMotion;
	#endif
}
#endif

#endif // CS
