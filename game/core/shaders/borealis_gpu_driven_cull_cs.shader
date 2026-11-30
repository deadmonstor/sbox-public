// borealis_gpu_driven_cull_cs: a standalone module, the whole shader for Borealis.Gpu (docs/reference/borealis-standalone-modules.md).
//-------------------------------------------------------------------------------------------------------------------------------------------------------------
// HEADER: DevShader = true;
// HEADER: Description = "Borealis GPU-driven aggregates: culls a layer's fragments by frustum and size and writes their instance records and indirect commands.";

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

#include "sbox/pass.slangh"

Mode( Default );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#include "sbox/system.slangh" // This should always be the first include in COMMON

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
#if ( PROGRAM == VFX_PROGRAM_CS )
#include "sbox/view.slangh"
#include "sbox/record_offsets.slangh"
#include "sbox/lod_fade.slangh"
#include "sbox/gpu_driven_cull.slangh"
#include "sbox/receiver_mask.slangh"

// The visibility-driven forward pass: each fragment's frame stamp (written where the prepass draws ids, read in
// forward), the triangles that own a sample (marked after the prepass), and the index buffer of compacted triangles
RWByteAddressBuffer g_Stamps < Attribute( "BorealisCullStamps" ); >;
RWByteAddressBuffer g_Mask < Attribute( "BorealisCullMask" ); >;
RWByteAddressBuffer g_Compacted < Attribute( "BorealisCullCompacted" ); >;

cbuffer BorealisGpuDrivenCull_t
{
	uint g_nCullInput;			// byte offset of the view record, then a batch record each
	uint g_nCullBatches;
	uint g_nCullInstances;		// byte offset of the instance records
	uint g_nCullCommands;		// byte offset of the commands
	uint g_nCullFirstInstance;	// the first instance record's index in g_Frame
	uint g_nCullFragments;		// bindless slot of the fragment table
	uint g_nCullDraws;			// bindless slot of the draw table
	uint g_nCullRuns;			// byte offset of the multi-draws: first command slot and visible count each, or 0 to keep every slot
	uint g_nCullFrame;			// this frame's stamp
	uint g_nCullVisibility;		// bindless slot of each visibility fragment's first triangle bit
	uint g_nCullLodTable;		// bindless slot of the generated LOD table (128 bytes per draw record), or None
	uint g_nCullCapacity;		// indices g_Compacted holds
	uint g_nCullFragmentWords;	// g_Frame byte offset of instance 0's fragment word, for the id prepass (wraps)
	uint g_nCullListed;			// byte offset of the fragments forward compacts: dispatch arguments, then 32 bytes each
	uint g_nCullMeshletRuns;		// a prepass that culls meshlets: bindless slot of the meshlet runs (16 bytes per draw record); else None
	uint g_nCullLodCount;		// draw records the LOD table covers
	uint g_nCullCorners;		// compaction's (borealis_gpu_driven_compact_cs)
	uint g_nCullLodFadeNow;		// this frame's stamp for LOD fades: time in ticks of 1/256 s (bits 0-13) and frame (bits 14-23) (sbox/lod_fade.slangh)
	uint g_nCullLodFadeTicks;	// how long a LOD fade lasts, in ticks; 0: LODs switch at once
	uint g_nCullTransforms;	// bindless slot of the frame's transforms (g_TransformBuffer), for a mesh draw's instances against a receiver mask; else None
	uint g_nCullRowGroups;		// the dispatch's groups per row
	uint g_nCullPad0;
	uint g_nCullPad1;
	uint g_nCullPad2;
	uint g_nCullTiles;			// (batch, first fragment) per extra tile; the first tile of each batch is implicit
	uint g_nCullSeen;			// offset of one cleared stats flag per batch (zero where the view doesn't count)
	uint g_nCullGroups;			// total groups, counting first and extra tiles
	uint g_nCullPad3;
};


// The draw record of a draw's generated level in this view (view words 38 and 39), or the draw's own: a fragment's or a
// resident mesh's of a model without LODs, by its bounds and visibility fragment (whose byte keeps its level)
uint ViewLevelDraw( uint nDrawRecord, uint4 vLod, float3 vEye, float3 vCenter, float3 vExtents, uint nFragment )
{
	float4 vErrors;
	float2 vMore;
	uint nLevels = LoadLevels( g_nCullLodTable, g_nCullLodCount, nDrawRecord, vErrors, vMore );
	if ( nLevels == 0 )
		return nDrawRecord;

	uint nLevel = PickLod( vLod.z, asfloat( vLod.w ), vEye, vCenter, vExtents, nLevels, vErrors, vMore, nFragment );
	uint2 vRange;
	return nLevel > 0 ? LevelDraw( g_nCullLodTable, nDrawRecord, nLevel, vRange ) : nDrawRecord;
}

// One index of a draw, from its index page (16 or 32 bits)
uint LoadIndex( ByteAddressBuffer page, uint nIndex, bool b32 )
{
	if ( b32 )
		return page.Load( nIndex * 4 );

	uint nWord = page.Load( ( nIndex * 2 ) & ~3u );
	return ( nIndex & 1 ) != 0 ? nWord >> 16 : nWord & 0xffff;
}

void WriteDraw( uint nSlot, uint nTransform, uint nDraw, uint nIndexCount, uint nInstanceCount, uint nFirstIndex, uint nBaseVertex )
{
	g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nTransform );
	g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nDraw );

	uint nCommand = g_nCullCommands + nSlot * 20;
	g_Frame.Store( nCommand, nIndexCount );
	g_Frame.Store( nCommand + 4, nInstanceCount );
	g_Frame.Store( nCommand + 8, nFirstIndex );
	g_Frame.Store( nCommand + 12, nBaseVertex );
	g_Frame.Store( nCommand + 16, g_nCullFirstInstance + nSlot );
}

// Lanes that reach the same append share one reservation. In this cull each group owns one batch/run.
uint TakeWaveSlots( uint nCounter )
{
	uint nFirst = 0;
	uint nCount = WaveActiveCountBits( true );
	if ( WaveIsFirstLane() ) g_Frame.InterlockedAdd( nCounter, nCount, nFirst );
	return WaveReadLaneFirst( nFirst ) + WavePrefixCountBits( true );
}

uint TakeSlot( uint nRun )
{
	uint nIndex = TakeWaveSlots( g_nCullRuns + nRun * MultiDraw_Size + MultiDraw_Count );
	return g_Frame.Load( g_nCullRuns + nRun * MultiDraw_Size + MultiDraw_FirstSlot ) + nIndex;
}

[numthreads( 64, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint nThread : SV_GroupIndex )
{
	uint nGroup = vGroupId.y * g_nCullRowGroups + vGroupId.x;
	if ( nGroup >= g_nCullGroups )
		return;
	uint2 vTile = uint2( nGroup, 0 );
	if ( nGroup >= g_nCullBatches ) vTile = g_Frame.Load2( g_nCullTiles + ( nGroup - g_nCullBatches ) * 8 );
	uint nBatch = vTile.x;

	// View record (CullViewRecord): six planes, the camera and the squared size threshold, then whether it's a shadow view
	float4 vPlanes[6];
	// The same record for every lane, read as one (WaveReadLaneFirst): from the writable frame buffer the loads stay per lane
	// and kept the planes, camera and flags in VGPRs (82 to 53 on RDNA 2)
	[unroll]
	for ( uint p = 0; p < 6; p++ )
		vPlanes[p] = WaveReadLaneFirst( asfloat( g_Frame.Load4( g_nCullInput + CullViewRecord_Planes + p * CullViewRecord_PlanesStride ) ) );
	float4 vCamera = WaveReadLaneFirst( asfloat( g_Frame.Load4( g_nCullInput + CullViewRecord_CameraAndThreshold ) ) );
	uint4 vViewFlags = WaveReadLaneFirst( uint4( g_Frame.Load( g_nCullInput + CullViewRecord_Flags ), g_Frame.Load( g_nCullInput + CullViewRecord_KeepsSmallMeshes ), g_Frame.Load( g_nCullInput + CullViewRecord_SettledStamp ), g_Frame.Load( g_nCullInput + CullViewRecord_RestlessStamp ) ) );
	bool bShadow = ( vViewFlags.x & 1 ) != 0;

	// A sun shadow view's receiver mask: its buffer's bindless slot (None: none) and the mask's byte offset in it
	uint2 vReceivers = WaveReadLaneFirst( uint2( g_Frame.Load( g_nCullInput + CullViewRecord_ReceiverMask ), g_Frame.Load( g_nCullInput + CullViewRecord_ReceiverMaskAt ) ) );

	// A resident filter (bits 1-2) and its settled and restless stamps: a batch's casters are kept by when each last moved,
	// their words found by its record's sixth word (none: every one is kept)
	uint nFilter = ( vViewFlags.x >> 1 ) & 3;

	// Resident meshes: whether their size cull is off (a static shadow cache, kept while the camera moves), and their LOD's
	// camera and tangent of half its field of view, and screen width or (a texel view) texels per unit
	bool bMeshSize = ( vViewFlags.y & 1 ) == 0;
	float4 vLodCamera = asfloat( g_Frame.Load4( g_nCullInput + CullViewRecord_LodCamera ) );
	uint4 vLod = uint4( g_Frame.Load( g_nCullInput + CullViewRecord_LodWidth ), g_Frame.Load( g_nCullInput + CullViewRecord_LodTexels ), g_Frame.Load( g_nCullInput + CullViewRecord_LodMode ), g_Frame.Load( g_nCullInput + CullViewRecord_LodUnits ) );
	float flLodWidth = asfloat( vLod.x );
	bool bLodTexels = vLod.y != 0;

	// Batch record: first fragment record, fragments, the first fragment's transform slot, its first command slot (or,
	// compacting, its multi-draw); then its first visibility fragment, its multi-draw of compacted triangles, its flags
	// (1: the prepass draws its ids, 2: forward draws its triangles that own a sample, 4: a mesh draw's instances, 8:
	// resident meshes, bits 4-7 their LOD) and its first vertex bit. A mesh draw's instances have its draw record first,
	// and the g_Frame byte offset of their transform slots third; the CPU culled them; each has its own vertex bits, the
	// flags' top 24 bits apart. Resident meshes have their group's header record first, then a record each, and their
	// draw record third (bit 31: a list of a draw record per mesh in the fragment table instead, for meshes lit
	// differently); each has its own vertex bits too
	uint nBatchAt = g_nCullInput + CullViewRecord_Size + nBatch * BatchRecord_Size;
	uint4 vBatch = uint4( g_Frame.Load( nBatchAt + BatchRecord_First ), g_Frame.Load( nBatchAt + BatchRecord_Count ), g_Frame.Load( nBatchAt + BatchRecord_Transform ), g_Frame.Load( nBatchAt + BatchRecord_Run ) );
	uint4 vVisibility = uint4( g_Frame.Load( nBatchAt + BatchRecord_FirstVisibility ), g_Frame.Load( nBatchAt + BatchRecord_Moved ), g_Frame.Load( nBatchAt + BatchRecord_Flags ), g_Frame.Load( nBatchAt + BatchRecord_FirstVertexBit ) );
	bool bInstances = ( vVisibility.z & 4 ) != 0;
	bool bMeshes = ( vVisibility.z & 8 ) != 0;
	// Resident meshes: bit 7 means the draw dithers its LOD cross-fades (then below LOD 8)
	bool bBatchDithers = ( vVisibility.z & 0x88u ) == 0x88u;
	uint nBatchLod = ( vVisibility.z >> 4 ) & ( bBatchDithers ? 7u : 15u );
	uint nStride = ( vVisibility.z >> 8 ) & BatchStrideMask;

	ByteAddressBuffer fragments = g_bindless_VertexBuffers[ g_nCullFragments ];
	ByteAddressBuffer draws = g_bindless_VertexBuffers[ g_nCullDraws ];

	uint4 vHeader0 = 0;
	uint4 vHeader1 = 0;
	if ( bMeshes )
	{
		LoadMeshHeader( fragments, vBatch.x * ResidentMeshHeader_Size, vHeader0, vHeader1 );
	}

	// Counted for the draw counters (view flag 16), but not a mesh draw's instances, which the CPU culled and counts
	bool bCount = ( vViewFlags.x & 16 ) != 0 && !bInstances;
	bool bReceiverMask = vReceivers.x != None && ( !bInstances || g_nCullTransforms != None );
	bool bCountReceivers = bReceiverMask && ( vViewFlags.x & 16 ) != 0;
	bool bWorldBoxes = bReceiverMask && bInstances && g_Frame.Load( vBatch.z - 20 ) != 0;
	uint nSeenAt = bCount ? g_nCullSeen + nBatch * 4 : 0;
	{

		uint i = vTile.y + nThread;
		if ( i < vBatch.y )
		{
			bool bVisible = true;
			float3 vBoxCenter = 0;
			float3 vBoxExtents = 0;
			uint nTransform;
			uint nDrawRecord;
			if ( bInstances )
			{
				nTransform = g_Frame.Load( vBatch.z + i * 4 );
				nDrawRecord = vBatch.x;
			}
			else if ( bMeshes )
			{
				// Resident mesh record: centre and LOD scale, extents and transform slot. Culled as the CPU culls meshes, then
				// kept only where its LOD is the batch's
				uint nMeshAt = ( vBatch.x + 1 + i ) * ResidentMeshRecord_Size;
				float3 vCenter = asfloat( fragments.Load3( nMeshAt + ResidentMeshRecord_Center ) );
				float3 vExtents = asfloat( fragments.Load3( nMeshAt + ResidentMeshRecord_Extents ) );
				vBoxCenter = vCenter;
				vBoxExtents = vExtents;

				bVisible = BoundsKept( vPlanes, vCamera, bMeshSize, vCenter, vExtents );

				// Fading in the view that owns LOD fades (flag 64): in its old LOD's batch too, the transform word carrying how
				nTransform = fragments.Load( nMeshAt + ResidentMeshRecord_Transform );
				if ( bVisible )
				{
					float flLodScale = asfloat( fragments.Load( nMeshAt + ResidentMeshRecord_LodScale ) );
					uint nFade;
					bVisible = MeshLodKept( vHeader0, vHeader1, vCenter, flLodScale, vLodCamera, flLodWidth, bLodTexels, ( vViewFlags.x & 64 ) != 0, nTransform, nBatchLod, bBatchDithers, g_nCullLodFadeNow, g_nCullLodFadeTicks, nFade );
					nTransform |= nFade << 24;
				}
				nDrawRecord = ( vBatch.z & 0x80000000u ) != 0 ? fragments.Load( ( vBatch.z & 0x7fffffffu ) * FragmentRecord_Size + i * 4 ) : vBatch.z;

				// A model without LODs of its own: its draw's generated level, as a fragment's
				if ( bVisible && ( vHeader0.x & 0xff ) <= 1 )
					nDrawRecord = ViewLevelDraw( nDrawRecord, vLod, vLodCamera.xyz, vCenter, vExtents, vVisibility.x != None ? vVisibility.x + i : None );
			}
			else
			{
				// Fragment record: centre and draw record, extents and fragment index (bit 31: casts no shadow)
				uint nFragmentAt = ( vBatch.x + i ) * FragmentRecord_Size;
				float3 vCenter = asfloat( fragments.Load3( nFragmentAt + FragmentRecord_Center ) );
				float3 vExtents = asfloat( fragments.Load3( nFragmentAt + FragmentRecord_Extents ) );
				uint nInstance = fragments.Load( nFragmentAt + FragmentRecord_Instance );
				vBoxCenter = vCenter;
				vBoxExtents = vExtents;

				bVisible = !( bShadow && ( nInstance & 0x80000000u ) != 0 ) && BoundsKept( vPlanes, vCamera, true, vCenter, vExtents );

				nTransform = vBatch.z + ( nInstance & 0x7fffffffu );
				nDrawRecord = fragments.Load( nFragmentAt + FragmentRecord_Draw );

				// Its generated level in this view (LodMode and LodUnits): that level's draw record from here on
				if ( bVisible )
					nDrawRecord = ViewLevelDraw( nDrawRecord, vLod, vLodCamera.xyz, vCenter, vExtents, vVisibility.x != None ? vVisibility.x + i : None );
			}

			if ( nFilter != 0 && vVisibility.y != None && !TakesMoved( nFilter, g_Frame.Load( vVisibility.y + i * 4 ), vViewFlags.z, vViewFlags.w ) )
				bVisible = false;

			bool bMaskCulled = false;

			// A caster whose shadow reaches no receiver of the view's map (sbox/receiver_mask.slangh). A mesh draw's instance's box is
			// its draw's model box, written before the batch's transform slots, moved by its transform. A skinned draw's instances
			// (base entries, with no transform) have their own world boxes there instead, in instance order, the last's w set; one
			// whose extents' w is set has no box and is kept
			if ( bVisible && bReceiverMask )
			{
				bool bTested = true;
				if ( bInstances )
				{
					if ( bWorldBoxes )
					{
						uint nBoxAt = vBatch.z - ( vBatch.y - i ) * 32;
						uint4 vExtentsWords = g_Frame.Load4( nBoxAt + 16 );
						bTested = vExtentsWords.w == 0;
						if ( bTested )
						{
							vBoxCenter = asfloat( g_Frame.Load3( nBoxAt ) );
							vBoxExtents = asfloat( vExtentsWords.xyz );
						}
					}
					else
					{
						float3 vModelCenter = asfloat( g_Frame.Load3( vBatch.z - 32 ) );
						float3 vModelExtents = asfloat( g_Frame.Load3( vBatch.z - 16 ) );
						ByteAddressBuffer transforms = g_bindless_VertexBuffers[ g_nCullTransforms ];
						uint nEntry = ( nTransform & 0xffffffu ) * 64;
						float4 vRow0 = asfloat( transforms.Load4( nEntry ) );
						float4 vRow1 = asfloat( transforms.Load4( nEntry + 16 ) );
						float4 vRow2 = asfloat( transforms.Load4( nEntry + 32 ) );
						float3x3 mRotation = float3x3( vRow0.xyz, vRow1.xyz, vRow2.xyz );
						vBoxCenter = mul( mRotation, vModelCenter ) + float3( vRow0.w, vRow1.w, vRow2.w );
						vBoxExtents = mul( abs( mRotation ), vModelExtents );
					}
				}
				if ( bTested )
				{
					bVisible = ReceiverMaskKeeps( g_bindless_VertexBuffers[ vReceivers.x ], vReceivers.y, vBoxCenter, vBoxExtents );
					bMaskCulled = !bVisible;
				}
			}

			uint nDrawAt = nDrawRecord * DrawRecord_Size;
			if ( bCountReceivers )
			{
				uint nMaskTriangles = 0;
				if ( bMaskCulled )
					nMaskTriangles = draws.Load( nDrawAt + DrawRecord_IndexCount ) / 3;
				uint nMaskCulled = WaveActiveSum( nMaskTriangles );
				if ( nMaskCulled != 0 && WaveIsFirstLane() )
					CountMaskCulled( nMaskCulled );
			}
			if ( !bVisible && g_nCullRuns != 0 )
				return;

			// A rejected compacted instance has no draw, so only readers fetch the draw record.
			uint4 vDraw = uint4( draws.Load( nDrawAt + DrawRecord_FirstIndex ), draws.Load( nDrawAt + DrawRecord_IndexCount ), draws.Load( nDrawAt + DrawRecord_BaseVertex ), draws.Load( nDrawAt + DrawRecord_IndexPage ) );
			uint nFragment = vVisibility.x != None ? vVisibility.x + i : None;
			uint nVertexBase = vVisibility.w != None ? vVisibility.w + i * nStride : None;

			// A fragment the view's tests and filter keep, not one left for the Hi-Z's second phase
			bool bDeferred = g_nCullRuns != 0 && bVisible && HiZDeferred( vViewFlags, vVisibility, vBoxCenter, vBoxExtents, nTransform, nDrawRecord, vDraw.xyz, nVertexBase, nFragment, vBatch.w, true, g_nCullMeshletRuns, nSeenAt );
			if ( bCount )
			{
				bool bSurvivor = bVisible && !bDeferred;
				uint nSurvivors = WaveActiveCountBits( bSurvivor );
				uint nTriangles = WaveActiveSum( bSurvivor ? vDraw.y / 3 : 0u );
				if ( nSurvivors != 0 && WaveIsFirstLane() )
				{
					uint nSeen;
					g_Frame.InterlockedOr( nSeenAt, 1, nSeen );
					CountSurvivors( vViewFlags.x, nSeen == 0 ? 1u : 0u, nSurvivors, nTriangles );
				}
			}

			if ( g_nCullRuns == 0 )
			{
				// Without compacting every fragment keeps its slot, with no instance where it's culled
				WriteDraw( vBatch.w + i, nTransform, nDrawRecord, vDraw.y, bVisible ? 1u : 0u, vDraw.x, vDraw.z );
			}
			else if ( bVisible && !bDeferred )
			{
				// Forward over a fragment the prepass drew ids for this frame: listed for the compaction pass
				bool bListed = false;
				if ( ( vVisibility.z & 2 ) != 0 && nFragment != None && nVertexBase != None && g_Stamps.Load( nFragment * 4 ) == g_nCullFrame )
				{
					uint nAt = TakeWaveSlots( g_nCullListed );
					uint nEntry = g_nCullListed + ListedArguments_Size + nAt * ListedFragment_Size;
					g_Frame.Store( nEntry + ListedFragment_Transform, nTransform );
					g_Frame.Store( nEntry + ListedFragment_Draw, nDrawRecord );
					g_Frame.Store( nEntry + ListedFragment_VertexBase, nVertexBase + vDraw.z );
					g_Frame.Store( nEntry + ListedFragment_Run, vBatch.w );
					g_Frame.Store( nEntry + ListedFragment_CompactRun, vVisibility.y );
					g_Frame.Store( nEntry + ListedFragment_Fragment, nFragment );
					bListed = true;
				}

				// A prepass that culls meshlets: an ids fragment whose draw has meshlets is listed for the meshlet pass
				// (borealis_meshlet_cull_cs), which draws those that can reach a sample; or, in a bucket drawn with task and
				// mesh shaders (its sixth word's top bit), takes a slot of the bucket's task run, a task group of
				// borealis_meshlet_ids each
				// (A depth prepass lists only aggregates' fragments: static meshes' draws have meshlets for shadow views.)
				bool bMeshlets = !bListed && ( vVisibility.z & 1 ) != 0 && ( vVisibility.z & BatchWhole ) == 0 && ( bShadow || ( vVisibility.z & 12 ) == 0 ) && g_nCullMeshletRuns != None && g_bindless_VertexBuffers[ g_nCullMeshletRuns ].Load( nDrawRecord * MeshletRun_Size + MeshletRun_Count ) - 1 < 4096u;
				if ( bMeshlets && ( vVisibility.y & TaskRun ) != 0 )
				{
					uint nSlot = TakeSlot( vVisibility.y & ~TaskRun );
					g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nTransform );
					g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nDrawRecord );
					g_Frame.Store( g_nCullFragmentWords + ( g_nCullFirstInstance + nSlot ) * 4, nFragment != None ? nVertexBase : None );
					g_Frame.Store( g_nCullCommands + nSlot * 20, nFragment );
					if ( nFragment != None )
						g_Stamps.Store( nFragment * 4, g_nCullFrame );
					bListed = true;
				}
				else if ( bMeshlets )
				{
					uint nAt = TakeWaveSlots( g_nCullListed );
					uint nEntry = g_nCullListed + ListedArguments_Size + nAt * ListedFragment_Size;
					g_Frame.Store( nEntry + ListedFragment_Transform, nTransform );
					g_Frame.Store( nEntry + ListedFragment_Draw, nDrawRecord );
					g_Frame.Store( nEntry + ListedFragment_VertexBase, nFragment != None ? nVertexBase : None );
					g_Frame.Store( nEntry + ListedFragment_Run, vBatch.w );
					g_Frame.Store( nEntry + ListedFragment_CompactRun, vVisibility.y );
					g_Frame.Store( nEntry + ListedFragment_Reserved0, 0 );
					g_Frame.Store( nEntry + ListedFragment_Reserved1, 0 );
					g_Frame.Store( nEntry + ListedFragment_Fragment, nFragment );
					if ( nFragment != None )
						g_Stamps.Store( nFragment * 4, g_nCullFrame );
					bListed = true;
				}

				if ( !bListed )
				{
					uint nSlot = TakeSlot( vBatch.w );
					WriteDraw( nSlot, nTransform, nDrawRecord, vDraw.y, 1, vDraw.x, vDraw.z );

					// The prepass's ids: this instance's fragment, and its stamp for forward this frame
					if ( ( vVisibility.z & 1 ) != 0 && !bShadow )
					{
						g_Frame.Store( g_nCullFragmentWords + ( g_nCullFirstInstance + nSlot ) * 4, nFragment != None ? nVertexBase : None );
						if ( nFragment != None && nVertexBase != None )
							g_Stamps.Store( nFragment * 4, g_nCullFrame );
					}
				}
			}
		}

	}

}

#endif // CS
