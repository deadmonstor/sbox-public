// borealis_meshlet_cull_cs: a standalone module, the whole shader for Borealis.Gpu (docs/reference/borealis-standalone-modules.md). Its
// reflection is what the backend's constants struct is checked against.
//-------------------------------------------------------------------------------------------------------------------------------------------------------------
// HEADER: DevShader = true;
// HEADER: Description = "Borealis meshlet culling: a group per fragment a depth prepass listed tests its meshlets against the view and draws those that can reach a sample from compacted indices.";

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

#include "sbox/pass.slangh"

Mode( Default );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#include "sbox/system.slangh" // This should always be the first include in COMMON

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#if ( PROGRAM == VFX_PROGRAM_CS )
#include "sbox/view.slangh"
#include "sbox/record_offsets.slangh"
#include "sbox/transform.slangh"
#include "sbox/meshlet.slangh"
#include "sbox/hiz.slangh"

#ifndef BINDLESS_VERTEX_BUFFERS_DECLARED
#define BINDLESS_VERTEX_BUFFERS_DECLARED
ByteAddressBuffer g_bindless_VertexBuffers[] EXTERNAL_DESC_SET( t, g_globalLateBoundBindlessSet, 17 );
#endif

// The sort pass's variant (g_nMeshletPass 3): its groupshared keys would cost the test pass its occupancy
DynamicCombo( D_SORT, 0..1, Sys( ALL ) );

// The call's region (listed fragments in; instance records, commands, multi-draw counts and fragment words out), the
// view's prepass compacted indices, 32-bit and 16-bit (each one's cursor is its first word) and, per visibility fragment, the frame, where its kept
// triangles start in the compacted indices (None: drawn whole) and how many, for its forward compaction; and the copy
// jobs the test pass leaves for the copy pass
RWByteAddressBuffer g_Frame < Attribute( "BorealisCullFrame" ); >;
RWByteAddressBuffer g_Compacted < Attribute( "BorealisMeshletCompacted" ); >;
RWByteAddressBuffer g_Compacted16 < Attribute( "BorealisMeshletCompacted16" ); >;
RWByteAddressBuffer g_MeshletStamps < Attribute( "BorealisMeshletStamps" ); >;
RWByteAddressBuffer g_MeshletJobs < Attribute( "BorealisMeshletJobs" ); >;

// A two-phase Hi-Z prepass's second phase: the view's Hi-Z (sbox/hiz.slangh), which its meshlets are culled against too
ByteAddressBuffer g_HiZ < Attribute( "BorealisHiZ" ); >;

// Constants: the float members are g_n-named too, as the backend's checker reads one prefix
cbuffer BorealisMeshletCull_t
{
	uint g_nMeshletListed;			// byte offset of the listed fragments: dispatch arguments, then 32 bytes each
	uint g_nMeshletInstances;		// byte offset of the instance records
	uint g_nMeshletCommands;		// byte offset of the commands
	uint g_nMeshletFirstInstance;	// the first instance record's index in g_Frame
	uint g_nMeshletRuns;			// byte offset of the multi-draws: first command slot and count each
	uint g_nMeshletDraws;			// bindless slot of the draw table
	uint g_nMeshletRunTable;		// bindless slot of the meshlet runs, 16 bytes per draw record
	uint g_nMeshletCapacity;		// indices g_Compacted and g_Compacted16 hold
	uint g_nMeshletFragmentWords;	// g_Frame byte offset of instance 0's fragment word for the ids (wraps), or None
	uint g_nMeshletSamples;			// the depth target's samples: 1 or 4 cull meshlets between samples, others don't
	uint g_nMeshletPass;			// 0: test and place (a group per listed fragment), 1: copy (a group per job), 2: test and place for a shadow view, 3: sort (D_SORT, a group per multi-draw)
	uint g_nMeshletFrame;			// this frame's stamp
	float4 g_nMeshletViewport;		// width and height in pixels, the copy jobs a call may take, and the copy dispatch's groups a row
	float4 g_nMeshletClipX;			// world to clip: x, y, z, w = dot( row, float4( world, 1 ) ), y before the vertex shaders negate it
	float4 g_nMeshletClipY;
	float4 g_nMeshletClipZ;
	float4 g_nMeshletClipW;
	uint g_nMeshletHiZWidth;		// a second phase's Hi-Z: level 0's size and its levels (0: no Hi-Z test)
	uint g_nMeshletHiZHeight;
	uint g_nMeshletHiZLevels;
	uint g_nMeshletHiZCounts;		// byte offset of the second phase's HiZCandidates in g_Frame, whose occluded indices the culled meshlets' join
	float4 g_nMeshletHiZDepth;		// the depth range the view draws into (its minimum and maximum), which the Hi-Z holds
};

static const uint None = 0xffffffffu;

// Meshlets a group takes of a fragment at a time: at most four chunks a fragment (BackendContext.MeshletChunks)
static const uint ChunkMeshlets = 1024;

uint LoadIndex( ByteAddressBuffer page, uint nIndex, bool b32 )
{
	if ( b32 )
		return page.Load( nIndex * 4 );

	uint nWord = page.Load( ( nIndex * 2 ) & ~3u );
	return ( nIndex & 1 ) != 0 ? nWord >> 16 : nWord & 0xffff;
}

uint TakeSlot( uint nRun )
{
	uint nIndex;
	g_Frame.InterlockedAdd( g_nMeshletRuns + nRun * MultiDraw_Size + MultiDraw_Count, 1, nIndex );
	return g_Frame.Load( g_nMeshletRuns + nRun * MultiDraw_Size + MultiDraw_FirstSlot ) + nIndex;
}

// An instance record and its command, and the ids' fragment word
void WriteDraw( uint nSlot, uint nTransform, uint nDraw, uint nVertexBase, uint nIndexCount, uint nFirstIndex, uint nBaseVertex )
{
	g_Frame.Store( g_nMeshletInstances + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nTransform );
	g_Frame.Store( g_nMeshletInstances + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nDraw );

	uint nCommand = g_nMeshletCommands + nSlot * 20;
	g_Frame.Store( nCommand, nIndexCount );
	g_Frame.Store( nCommand + 4, 1 );
	g_Frame.Store( nCommand + 8, nFirstIndex );
	g_Frame.Store( nCommand + 12, nBaseVertex );
	g_Frame.Store( nCommand + 16, g_nMeshletFirstInstance + nSlot );

	if ( g_nMeshletFragmentWords != None )
		g_Frame.Store( g_nMeshletFragmentWords + ( g_nMeshletFirstInstance + nSlot ) * 4, nVertexBase );
}

// The view the meshlets are culled against
MeshletView View()
{
	MeshletView view;
	view.vClipX = g_nMeshletClipX;
	view.vClipY = g_nMeshletClipY;
	view.vClipZ = g_nMeshletClipZ;
	view.vClipW = g_nMeshletClipW;
	view.vViewport = g_nMeshletViewport.xy;
	view.nSamples = g_nMeshletSamples;
	return view;
}

// A meshlet's box under its instance's transform wholly behind the Hi-Z: its nearest depth (mapped into the viewport's
// depth range) behind the farthest of the Hi-Z texels under its screen rectangle, at the level where it spans 2x2 at most;
// a box that reaches the near plane isn't
float LoadHiZ( uint nOffset, uint2 vSize, uint2 vTexel )
{
	vTexel = min( vTexel, vSize - 1 );
	return asfloat( g_HiZ.Load( ( nOffset + vTexel.y * vSize.x + vTexel.x ) * 4 ) );
}

bool MeshletHidden( MeshletView view, float3 vCenter, float3 vExtents, float3x4 mTransform )
{
	float4 vC = MeshletClip( view, mul( mTransform, float4( vCenter, 1 ) ), 1 );
	float4 vA0 = MeshletClip( view, float3( mTransform[0][0], mTransform[1][0], mTransform[2][0] ) * vExtents.x, 0 );
	float4 vA1 = MeshletClip( view, float3( mTransform[0][1], mTransform[1][1], mTransform[2][1] ) * vExtents.y, 0 );
	float4 vA2 = MeshletClip( view, float3( mTransform[0][2], mTransform[1][2], mTransform[2][2] ) * vExtents.z, 0 );

	float flNear = 0;
	float2 vMin = 1e30;
	float2 vMax = -1e30;
	// A loop, not unrolled: the eight corners at once held the culls 9 VGPRs over (75 to 66), Hi-Z off or not
	[loop]
	for ( uint k = 0; k < 8; k++ )
	{
		float4 v = vC + ( ( k & 1 ) != 0 ? vA0 : -vA0 ) + ( ( k & 2 ) != 0 ? vA1 : -vA1 ) + ( ( k & 4 ) != 0 ? vA2 : -vA2 );
		if ( !( v.w > 1e-4 ) )
			return false;

		flNear = max( flNear, v.z / v.w );
		float2 vPixel = float2( v.x / v.w * 0.5 + 0.5, 0.5 - v.y / v.w * 0.5 ) * view.vViewport;
		vMin = min( vMin, vPixel );
		vMax = max( vMax, vPixel );
	}

	if ( flNear >= 1 )
		return false;
	flNear = g_nMeshletHiZDepth.x + flNear * ( g_nMeshletHiZDepth.y - g_nMeshletHiZDepth.x );

	vMin = max( vMin, 0 );
	vMax = min( vMax, view.vViewport - 1 );
	if ( any( vMin > vMax ) )
		return false;

	uint2 vSize = uint2( g_nMeshletHiZWidth, g_nMeshletHiZHeight );
	uint2 a, b;
	uint nLevel = HiZLevelOf( vMin, vMax, g_nMeshletHiZLevels, a, b );
	uint2 vLevelSize = HiZLevelSize( vSize, nLevel );
	uint nOffset = HiZLevelOffset( vSize, nLevel );
	float flFar = min( min( LoadHiZ( nOffset, vLevelSize, a ), LoadHiZ( nOffset, vLevelSize, uint2( b.x, a.y ) ) ),
		min( LoadHiZ( nOffset, vLevelSize, uint2( a.x, b.y ) ), LoadHiZ( nOffset, vLevelSize, b ) ) );
	return flNear < flFar;
}

// The kept meshlets of the chunk a group is on: first triangle << 8 | triangles
groupshared uint gs_Kept[ChunkMeshlets];
groupshared uint gs_KeptOffset[ChunkMeshlets]; // padded triangle offset claimed alongside the meshlet's slot
groupshared uint gs_Hidden;
groupshared uint gs_Count;
groupshared uint gs_Triangles;
groupshared uint gs_Padded;
groupshared uint gs_At;
groupshared uint gs_Jobs;
groupshared uint gs_Hole;

// Below this share of a fragment's triangles culled, copying the rest costs more than drawing them: it draws whole
static const float WholeKept = 0.7;

// The copy pass: a group per job, each job one kept meshlet's indices (destination, source, indices, page slot with bit 31
// for 32-bit indices), after the header: the jobs asked for (which may pass the limit), then the dispatch's groups for the
// jobs that fit, in rows of g_nMeshletViewport.w (the device's dispatch limits hold whatever was asked for). A 16-bit page's
// meshlets go to the 16-bit buffer two indices a word, an odd triangle count padded with a triangle of its last index
void Copy( uint nJob, uint nThread )
{
	if ( nJob >= min( g_MeshletJobs.Load( 0 ), uint( g_nMeshletViewport.z ) ) )
		return;

	uint4 vJob = g_MeshletJobs.Load4( 16 + nJob * 16 );

	// A meshlet's triangles at most (255, padded), what it writes within the compacted buffer (a 16-bit one's odd triangle
	// count padded with a triangle, as the test pass reserved it): anything else isn't a job this call wrote
	bool b32 = ( vJob.w & 0x80000000u ) != 0;
	uint nWritten = b32 ? vJob.z : vJob.z + ( ( vJob.z / 3 ) & 1 ) * 3;
	if ( vJob.z > 768 || vJob.x >= g_nMeshletCapacity || nWritten > g_nMeshletCapacity - vJob.x )
		return;
	ByteAddressBuffer page = g_bindless_VertexBuffers[ vJob.w & 0x7fffffffu ];
	if ( b32 )
	{
		for ( uint i = nThread; i < vJob.z; i += 64 )
			g_Compacted.Store( ( vJob.x + i ) * 4, LoadIndex( page, vJob.y + i, true ) );
		return;
	}

	uint nPadded = nWritten;
	for ( uint w = nThread; w * 2 < nPadded; w += 64 )
	{
		// Aligned source pairs are already packed. Only unaligned pairs and the last padded word need unpacking.
		uint i = w * 2;
		uint nPair;
		if ( ( vJob.y & 1 ) == 0 && i + 1 < vJob.z )
			nPair = page.Load( ( vJob.y + i ) * 2 );
		else
		{
			uint i0 = min( i, vJob.z - 1 );
			uint i1 = min( i + 1, vJob.z - 1 );
			nPair = LoadIndex( page, vJob.y + i0, false ) | LoadIndex( page, vJob.y + i1, false ) << 16;
		}
		g_Compacted16.Store( ( vJob.x / 2 + w ) * 4, nPair );
	}
}

#if D_SORT
// The sort pass: a group per multi-draw of the call, after the copy. Its commands nearest first, by the view's depth
// (clip w - z, which grows away from the viewer for perspective and orthographic, reversed depth or not) of each command's
// first instance's origin: a depth-only pass drawn front to back lets the depth test drop the pixels behind what it drew.
// A counting sort into SortBins between the run's nearest and farthest (on the depth's ordered float bits, so finer near):
// near enough to front to back, in three passes over the commands. Only commands move: each names its own instance record
// (as the resident squeeze moves them). The copy jobs buffer, free once the copy pass ran, holds them meanwhile. A
// multi-draw of more than SortCommands stays as it is. The keys, bins and range fit in 32 KiB of shared memory, the most AMD and
// Intel offer (8192 keys didn't)
static const uint SortCommands = 7680;
static const uint SortThreads = 512;
static const uint SortBins = 256;
groupshared uint gs_Key[SortCommands];
groupshared uint gs_Bins[SortBins];
groupshared uint gs_Low;
groupshared uint gs_High;

void SortRun( uint nRun, uint nThread )
{
	uint nRunAt = g_nMeshletRuns + nRun * MultiDraw_Size;
	uint nFirst = g_Frame.Load( nRunAt + MultiDraw_FirstSlot );
	uint nCount = g_Frame.Load( nRunAt + MultiDraw_Count );
	if ( nCount < 2 || nCount > SortCommands || ( nFirst + nCount ) * 20 > uint( g_nMeshletViewport.z ) * 16 )
		return;

	if ( nThread < SortBins )
		gs_Bins[nThread] = 0;
	if ( nThread == 0 )
	{
		gs_Low = None;
		gs_High = 0;
	}
	GroupMemoryBarrierWithGroupSync();

	// Each command copied out, its depth as an ordered uint (None: empty, drawn last), and the run's range
	for ( uint i = nThread; i < nCount; i += SortThreads )
	{
		uint nAt = g_nMeshletCommands + ( nFirst + i ) * 20;
		uint4 vCommand = g_Frame.Load4( nAt );
		uint nFirstInstance = g_Frame.Load( nAt + 16 );
		g_MeshletJobs.Store4( 16 + ( nFirst + i ) * 20, vCommand );
		g_MeshletJobs.Store( 16 + ( nFirst + i ) * 20 + 16, nFirstInstance );

		uint nKey = None;
		if ( vCommand.x != 0 && vCommand.y != 0 )
		{
			uint nTransform = g_Frame.Load( g_nMeshletInstances + ( nFirstInstance - g_nMeshletFirstInstance ) * InstanceRecord_Size + InstanceRecord_Transform );
			float3x4 mTransform = g_TransformData[nTransform & 0xffffffu].transform;
			float4 vOrigin = float4( mTransform[0][3], mTransform[1][3], mTransform[2][3], 1 );
			nKey = asuint( dot( g_nMeshletClipW, vOrigin ) - dot( g_nMeshletClipZ, vOrigin ) );
			nKey = min( ( nKey & 0x80000000u ) != 0 ? ~nKey : nKey | 0x80000000u, None - 1 );
			InterlockedMin( gs_Low, nKey );
			InterlockedMax( gs_High, nKey );
		}
		gs_Key[i] = nKey;
	}
	GroupMemoryBarrierWithGroupSync();

	// Nothing drawn: nothing to order
	uint nLow = gs_Low;
	if ( nLow > gs_High )
		return;

	// Each command's bin, and the bins' counts
	float flScale = float( SortBins ) / ( float( gs_High - nLow ) + 1.0 );
	for ( uint i = nThread; i < nCount; i += SortThreads )
	{
		uint nKey = gs_Key[i];
		uint nBin = nKey == None ? SortBins - 1 : min( uint( float( nKey - nLow ) * flScale ), SortBins - 1 );
		gs_Key[i] = nBin;
		InterlockedAdd( gs_Bins[nBin], 1 );
	}
	GroupMemoryBarrierWithGroupSync();

	// Where each bin starts: an exclusive scan of the counts
	uint nOwn = nThread < SortBins ? gs_Bins[nThread] : 0;
	for ( uint d = 1; d < SortBins; d <<= 1 )
	{
		uint nAdd = nThread < SortBins && nThread >= d ? gs_Bins[nThread - d] : 0;
		GroupMemoryBarrierWithGroupSync();
		if ( nThread < SortBins )
			gs_Bins[nThread] += nAdd;
		GroupMemoryBarrierWithGroupSync();
	}
	if ( nThread < SortBins )
		gs_Bins[nThread] -= nOwn;

	// And every command copied out before any is written back
	AllMemoryBarrierWithGroupSync();
	for ( uint i = nThread; i < nCount; i += SortThreads )
	{
		uint nTo;
		InterlockedAdd( gs_Bins[gs_Key[i]], 1, nTo );
		uint nFromAt = 16 + ( nFirst + i ) * 20;
		uint nAt = g_nMeshletCommands + ( nFirst + nTo ) * 20;
		g_Frame.Store4( nAt, g_MeshletJobs.Load4( nFromAt ) );
		g_Frame.Store( nAt + 16, g_MeshletJobs.Load( nFromAt + 16 ) );
	}
}

[numthreads( SortThreads, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint nThread : SV_GroupIndex )
{
	SortRun( vGroupId.x, nThread );
}
#else

// A group per listed fragment, its meshlets in chunks of ChunkMeshlets: tests each chunk's meshlets and draws those that
// can reach a sample from room of the chunk's own in the compacted indices, from the bucket's compacted multi-draw
// (MeshletChunks slots a fragment), leaving a copy job per kept meshlet for the copy pass. A fragment of one chunk draws
// whole from its page when most of its triangles are kept, or when there's no room, and stamps what it drew for its
// forward compaction; of several chunks, the first without room draws the fragment whole, once.
// A listed entry: transform, draw record, the vertices' first bit for the ids, its multi-draw, its bucket's compacted
// multi-draw, two words zeroed by the culling, its visibility fragment or None
[numthreads( 64, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint nThread : SV_GroupIndex )
{
	if ( g_nMeshletPass == 1 )
	{
		Copy( vGroupId.y * uint( g_nMeshletViewport.w ) + vGroupId.x, nThread );
		return;
	}

	// The listed arguments' fourth word: where the entries start past the arguments (a Hi-Z prepass's second phase lists
	// after its first's, borealis_hiz_cs)
	uint nEntry = g_nMeshletListed + ListedArguments_Size + g_Frame.Load( g_nMeshletListed + ListedArguments_Entries ) + vGroupId.x * ListedFragment_Size;
	uint nDrawRecord = g_Frame.Load( nEntry + ListedFragment_Draw );
	ByteAddressBuffer runs = g_bindless_VertexBuffers[ g_nMeshletRunTable ];
	uint nRunAt = nDrawRecord * MeshletRun_Size;
	uint4 vRun = uint4( runs.Load( nRunAt + MeshletRun_Page ), runs.Load( nRunAt + MeshletRun_First ), runs.Load( nRunAt + MeshletRun_Count ), runs.Load( nRunAt + MeshletRun_Global ) );
	uint nMeshlets = min( vRun.z, 4 * ChunkMeshlets );
	bool bOneChunk = nMeshlets <= ChunkMeshlets;
	ByteAddressBuffer meshlets = g_bindless_VertexBuffers[ vRun.x ];
	uint nTransform = g_Frame.Load( nEntry + ListedFragment_Transform );
	float3x4 mTransform = g_TransformData[ nTransform & 0xffffffu ].transform; // the top byte is a LOD fade's, kept in the records it writes
	uint nVertexBase = g_Frame.Load( nEntry + ListedFragment_VertexBase );
	uint nFragment = g_Frame.Load( nEntry + ListedFragment_Fragment );
	ByteAddressBuffer draws = g_bindless_VertexBuffers[ g_nMeshletDraws ];
	uint nDrawAt = nDrawRecord * DrawRecord_Size;
	uint4 vDraw = uint4( draws.Load( nDrawAt + DrawRecord_FirstIndex ), draws.Load( nDrawAt + DrawRecord_IndexCount ), draws.Load( nDrawAt + DrawRecord_BaseVertex ), draws.Load( nDrawAt + DrawRecord_IndexPage ) );
	bool b32 = ( draws.Load( nDrawAt + DrawRecord_Flags ) & 2 ) != 0;
	uint nPage = vDraw.w | ( b32 ? 0x80000000u : 0 );
	bool bWhole = false;
	MeshletView view = View();
	bool bShadow = g_nMeshletPass == 2;
	bool bHiZ = g_nMeshletHiZLevels != 0 && g_nMeshletPass == 0;

	for ( uint nChunk = 0; nChunk < nMeshlets && !bWhole; nChunk += ChunkMeshlets )
	{
		uint nChunkMeshlets = min( nMeshlets - nChunk, ChunkMeshlets );
		if ( nThread == 0 )
		{
			gs_Count = 0;
			gs_Triangles = 0;
			gs_Padded = 0;
			gs_Hole = None;
			gs_Hidden = 0;
		}
		GroupMemoryBarrierWithGroupSync();

		// Reserve one run per wave. Each lane carries its offset into that run, so jobs don't need to scan again.
		for ( uint first = 0; first < nChunkMeshlets; first += 64 )
		{
			uint m = first + nThread;
			uint firstTriangle = 0, triangles = 0, hidden = 0;
			if ( m < nChunkMeshlets )
			{
				uint nAt = ( vRun.y + nChunk + m ) * MeshletRecord_Size;
				uint4 r0 = uint4( meshlets.Load3( nAt + MeshletRecord_Center ), meshlets.Load( nAt + MeshletRecord_FirstTriangle ) );
				uint4 r1 = uint4( meshlets.Load3( nAt + MeshletRecord_Extents ), meshlets.Load( nAt + MeshletRecord_TriangleCount ) );
				if ( !MeshletOutside( view, asfloat( r0.xyz ), asfloat( r1.xyz ), mTransform, bShadow ) )
				{
					if ( bHiZ && MeshletHidden( view, asfloat( r0.xyz ), asfloat( r1.xyz ), mTransform ) )
						hidden = r1.w;
					else
					{
						firstTriangle = r0.w;
						triangles = r1.w;
					}
				}
			}

			uint padded = b32 ? triangles : triangles + ( triangles & 1u );
			uint waveCount = WaveActiveCountBits( triangles != 0 );
			uint waveTriangles = WaveActiveSum( triangles );
			uint wavePadded = WaveActiveSum( padded );
			uint waveHidden = WaveActiveSum( hidden );
			uint localSlot = WavePrefixCountBits( triangles != 0 );
			uint localOffset = WavePrefixSum( padded );
			uint baseSlot = 0, baseOffset = 0;
			if ( WaveIsFirstLane() )
			{
				if ( waveCount != 0 )
				{
					InterlockedAdd( gs_Count, waveCount, baseSlot );
					InterlockedAdd( gs_Padded, wavePadded, baseOffset );
					InterlockedAdd( gs_Triangles, waveTriangles );
				}
				if ( waveHidden != 0 )
					InterlockedAdd( gs_Hidden, waveHidden );
			}
			baseSlot = WaveReadLaneFirst( baseSlot );
			baseOffset = WaveReadLaneFirst( baseOffset );
			if ( triangles != 0 )
			{
				uint slot = baseSlot + localSlot;
				gs_Kept[slot] = firstTriangle << 8 | ( triangles & 0xff );
				gs_KeptOffset[slot] = baseOffset + localOffset;
			}
		}

		GroupMemoryBarrierWithGroupSync();
		if ( bHiZ && nThread == 0 && gs_Hidden != 0 )
		{
			uint nBefore;
			g_Frame.InterlockedAdd( g_nMeshletHiZCounts + HiZCandidates_OccludedIndices, gs_Hidden * 3, nBefore );
		}
		uint nKeptMeshlets = gs_Count;
		uint nKept = gs_Triangles;
		uint nPadded = gs_Padded;
		if ( nKept == 0 )
		{
			if ( bOneChunk && nThread == 0 && nFragment != None )
				g_MeshletStamps.Store4( nFragment * 16, uint4( g_nMeshletFrame, None, 0, 0 ) );
			GroupMemoryBarrierWithGroupSync();
			continue;
		}

		if ( nThread == 0 )
		{
			// Room for its kept triangles and a copy job per kept meshlet; else whole
			uint nStart = None;
			uint nJobs = None;
			if ( !bOneChunk || float( nKept ) < WholeKept * float( vDraw.y / 3 ) )
			{
				g_MeshletJobs.InterlockedAdd( 0, nKeptMeshlets, nJobs );
				if ( nJobs + nKeptMeshlets > uint( g_nMeshletViewport.z ) )
				{
					// No room: the slots it took below the capacity would keep whatever an earlier call left there, and
					// the copy pass runs every slot up to the count, so they're zeroed (a job of no indices)
					gs_Hole = nJobs;
					nJobs = None;
				}
				else
				{
					// The copy dispatch covers the jobs up to the furthest that fit, a row of groups at a time
					uint nEnd = nJobs + nKeptMeshlets;
					uint nWidth = uint( g_nMeshletViewport.w );
					uint nBefore;
					g_MeshletJobs.InterlockedMax( 4, min( nEnd, nWidth ), nBefore );
					g_MeshletJobs.InterlockedMax( 8, ( nEnd + nWidth - 1 ) / nWidth, nBefore );

					// A buffer made this frame starts its cursor wherever: whole draws until its first clear
					if ( b32 )
						g_Compacted.InterlockedAdd( 0, nPadded * 3, nStart );
					else
						g_Compacted16.InterlockedAdd( 0, nPadded * 3, nStart );
					if ( nStart < 4 || nStart >= g_nMeshletCapacity || nPadded * 3 > g_nMeshletCapacity - nStart )
						nStart = None;
				}
			}

			gs_At = nStart;
			gs_Jobs = nJobs;
			if ( nStart != None )
			{
				// The bucket's compacted multi-draws: 32-bit, then 16-bit
				WriteDraw( TakeSlot( g_Frame.Load( nEntry + ListedFragment_CompactRun ) + ( b32 ? 0 : 1 ) ), nTransform, nDrawRecord, nVertexBase, nPadded * 3, nStart, vDraw.z );
				if ( bOneChunk && nFragment != None )
					g_MeshletStamps.Store4( nFragment * 16, uint4( g_nMeshletFrame, nStart, nPadded, b32 ? 0 : 1 ) );
			}
			else
			{
				// Whole, once a fragment: a chunk without room ends its fragment's chunks
				WriteDraw( TakeSlot( g_Frame.Load( nEntry + ListedFragment_Run ) ), nTransform, nDrawRecord, nVertexBase, vDraw.y, vDraw.x, vDraw.z );
				if ( bOneChunk && nFragment != None )
					g_MeshletStamps.Store4( nFragment * 16, uint4( g_nMeshletFrame, None, vDraw.y / 3, 0 ) );
			}
		}

		GroupMemoryBarrierWithGroupSync();
		uint nAt = gs_At;
		uint nJobs = gs_Jobs;
		uint nHole = gs_Hole;
		for ( uint k = nThread; nHole != None && k < nKeptMeshlets && nHole + k < uint( g_nMeshletViewport.z ); k += 64 )
			g_MeshletJobs.Store4( 16 + ( nHole + k ) * 16, uint4( 0, 0, 0, 0 ) );
		if ( nAt == None )
		{
			// Jobs it took but has no room for copy nothing; its earlier chunks' kept meshlets are drawn twice, which the
			// depth test makes harmless
			for ( uint k = nThread; nJobs != None && k < nKeptMeshlets; k += 64 )
				g_MeshletJobs.Store4( 16 + ( nJobs + k ) * 16, uint4( 0, 0, 0, 0 ) );
			bWhole = true;
			GroupMemoryBarrierWithGroupSync();
			continue;
		}

		// Offsets are already exclusive and include any 16-bit pair padding.
		for ( uint c = nThread; c < nKeptMeshlets; c += 64 )
		{
			uint nKeptAt = gs_Kept[c];
			g_MeshletJobs.Store4( 16 + ( nJobs + c ) * 16, uint4( nAt + gs_KeptOffset[c] * 3, vDraw.x + ( nKeptAt >> 8 ) * 3, ( nKeptAt & 0xff ) * 3, nPage ) );
		}
		GroupMemoryBarrierWithGroupSync();
	}
}
#endif // D_SORT

#endif // CS
