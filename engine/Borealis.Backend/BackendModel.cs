using Borealis.Gpu;
using Borealis.Source2.Models;
using Borealis.Source2.Shaders;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Borealis.Backend;

/// <summary>
/// What a draw binds: its vertex and index buffers, where in them, and how its vertices are laid out; and where the
/// same geometry is in <see cref="GpuDrivenTables"/>' pages, when it's there.
/// </summary>
internal readonly record struct DrawGeometry( BufferHandle Vertices, long VertexOffset, BufferHandle Indices, long IndexOffset, IndexFormat IndexFormat, int BaseVertex, VertexLayout Layout, bool UncompressedTangentFrame, PooledGeometry? Pooled = null )
{
	/// <summary>The same vertices' positions alone, when the model has them (<see cref="BackendDevice.PositionStreams"/>).</summary>
	public BufferHandle Positions { get; init; }

	/// <summary>Where the draw's vertex buffer offset lands in <see cref="Positions"/>.</summary>
	public long PositionOffset { get; init; }

	/// <summary>The positions' layout: one 12-byte float position.</summary>
	public VertexLayout PositionLayout { get; init; }

	/// <summary>This draw fetching only positions, or itself when there's no positions-only copy.</summary>
	public DrawGeometry PositionsOnly => Positions.IsValid ? this with { Vertices = Positions, VertexOffset = PositionOffset, Layout = PositionLayout, Positions = default } : this;
}

/// <summary>
/// Geometry a <see cref="BackendContext"/> can draw: buffers per model mesh and draw call.
/// </summary>
internal interface IBackendGeometry
{
	/// <summary>What draw <paramref name="drawCall"/> of mesh <paramref name="mesh"/> binds.</summary>
	DrawGeometry For( int mesh, int drawCall );

	/// <summary>
	/// Note that the frame being recorded draws or skins it; false once it has been freed, and then nothing records with it.
	/// Every draw and dispatch asks before it binds the geometry's buffers.
	/// </summary>
	bool Use() => true;
}

/// <summary>
/// One vertex buffer of a skinned model mesh, as compute skinning (<c>skinning_cs</c>) reads it: where its vertices go in
/// the mesh's block of the vertex cache, and native's <c>VertexBufferLayout_t</c> (<c>DeriveVertexBufferLayoutFromFields</c>),
/// with -1 for a field it doesn't have.
/// </summary>
internal readonly record struct SkinnedVertexBuffer( BufferHandle Buffer, int VertexCount, int CacheOffset, int Stride, int BoneIndexOffset, int BoneIndexBits,
	int BoneWeightOffset, int NormalOffset, int TangentOffset, bool CompressedTangentFrame )
{
	/// <summary>Native's layout of a vertex buffer's fields for skinning.</summary>
	public static SkinnedVertexBuffer From( BufferHandle buffer, MeshVertexBuffer source, int cacheOffset )
	{
		int boneIndices = -1, boneIndexBits = 8, boneWeights = -1, normal = 0, tangent = -1;
		var compressed = false;
		foreach ( var field in source.Fields )
		{
			switch ( field.Semantic.ToUpperInvariant() )
			{
				case "BLENDINDICES":
					boneIndices = field.Offset;
					if ( field.Format is ColorFormat.R16G16B16A16_SINT or ColorFormat.R16G16_SINT or ColorFormat.R16G16B16A16_UINT or ColorFormat.R16G16_UINT ) boneIndexBits = 16;
					else if ( field.Format == ColorFormat.R10G10B10A2_UINT ) boneIndexBits = 10;
					break;
				case "BLENDWEIGHT" or "BLENDWEIGHTS":
					boneWeights = field.Offset;
					break;
				case "NORMAL":
					normal = field.Offset;
					compressed = field.Format is ColorFormat.R8G8B8A8_UNORM or ColorFormat.R10G10B10A2_UNORM;
					break;
				case "TANGENT":
					tangent = field.Offset;
					break;
			}
		}

		// skinning_cs reads by byte address, independently of the field's fixed-function format.
		if ( source.Count > 0 )
		{
			CheckLoad( source.Stride, 0, 12, "position" );
			CheckLoad( source.Stride, normal, compressed ? 4 : 12, "normal" );
			if ( !compressed && tangent != -1 ) CheckLoad( source.Stride, tangent, 16, "tangent" );
			if ( boneWeights != -1 ) CheckLoad( source.Stride, boneWeights, 4, "bone weights" );
			if ( boneIndices != -1 ) CheckLoad( source.Stride, boneIndices, boneIndexBits == 16 ? 8 : 4, "bone indices" );
		}

		return new SkinnedVertexBuffer( buffer, source.Count, cacheOffset, source.Stride, boneIndices, boneIndexBits, boneWeights, normal, tangent, compressed );
	}

	static void CheckLoad( int stride, int offset, int bytes, string field )
	{
		if ( offset < 0 || (long)offset + bytes > stride )
			throw new InvalidDataException( $"Skinning reads {bytes} bytes of {field} at byte {offset}, outside vertex stride {stride}" );
	}
}

/// <summary>
/// A draw of skinned vertices from the vertex cache: its geometry with the cache's layout (<see cref="VertexLayout.VertexCache"/>),
/// and where its two vertex id streams start - its first vertex among the mesh's draws, and its vertex buffer's place in the
/// mesh's block of the cache (native's <c>BindModelDrawCallVertexIds</c>).
/// </summary>
internal readonly record struct VertexCacheDraw( DrawGeometry Geometry, int FirstVertexId, int FirstCacheVertex );

/// <summary>
/// Geometry with skinned meshes: their vertex buffers as compute skinning reads them, and their draws from the vertex cache.
/// </summary>
internal interface ISkinnedGeometry : IBackendGeometry
{
	/// <summary>A skinned mesh's vertex buffers, in order; empty for a mesh that isn't skinned.</summary>
	SkinnedVertexBuffer[] SkinnedBuffers( int mesh );

	/// <summary>How a skinned mesh's draw reads the vertex cache, or null when the mesh isn't skinned.</summary>
	VertexCacheDraw? VertexCacheFor( int mesh, int drawCall );
}

/// <summary>
/// A vertex buffer's layout: its stride and its fields by the semantic shaders match them by. Equal layouts compare equal,
/// so pipelines are made once per variant and layout.
/// </summary>
internal sealed class VertexLayout : IEquatable<VertexLayout>
{
	public readonly record struct Field( VertexSemantic Semantic, int Index, VertexFormat Format, int Offset );

	public int Stride { get; }
	public Field[] Fields { get; }

	/// <summary>
	/// Drawn from the vertex cache: streams 2 and 3 are vertex ids (<c>TEXCOORD14</c>, <c>TEXCOORD15</c>), as native's
	/// <c>INPUT_LAYOUT_VARIATION_STREAM1_INSTANCEID_MORPH_VERT_ID</c> layouts read them, and the default stream moves to 4.
	/// </summary>
	public bool VertexCache { get; }

	readonly string key;

	public VertexLayout( int stride, Field[] fields, bool vertexCache = false )
	{
		Stride = stride;
		Fields = fields;
		VertexCache = vertexCache;
		key = $"{stride}:{string.Join( ",", fields )}{(vertexCache ? ":cache" : "")}";
	}

	/// <summary>The field a shader input reads, or null when the mesh has none (it reads the default stream).</summary>
	public Field? Find( VertexSemantic semantic, int index )
	{
		foreach ( var field in Fields )
		{
			if ( field.Semantic == semantic && field.Index == index ) return field;
		}

		return null;
	}

	public bool Equals( VertexLayout other ) => other is not null && key == other.key;
	public override bool Equals( object obj ) => Equals( obj as VertexLayout );
	public override int GetHashCode() => key.GetHashCode();
	public override string ToString() => key;
}

/// <summary>
/// A compiled s&amp;box model (<c>.vmdl_c</c>) on the GPU: every mesh's decoded vertex and index buffers, as they are in
/// the file. <see cref="Load"/> makes the <see cref="RenderMesh"/> Borealis draws from it: every LOD's draws with the
/// model's materials, its switch distances and bounds.
/// </summary>
/// <remarks>
/// Skinned meshes are given their skinning as native's model gives it (<c>RenderTools.GetModelMeshSkinning</c>): bones,
/// inverse bind poses, the model bone each is and the bind pose. Borealis then poses them by bones, in the vertex shader
/// with one weight and by compute skinning into the vertex cache with more, as native does. Morphs
/// aren't applied. Once its buffers are on the GPU their CPU copies are let go (<see cref="ModelFile.ReleaseBuffers"/>) when
/// the file can be read again; meshlet and level builds and traces decode them again as they need them.
/// </remarks>
public sealed class BackendModel : GpuMesh, IBackendGeometry, ISkinnedGeometry
{
	readonly BackendDevice device;
	readonly DrawGeometry[][] draws;

	/// <summary>
	/// Per draw, what's been asked for: its meshlets (bit 0, <see cref="FirstMeshletRequest"/>), its generated levels (bit 1)
	/// and by a colour pass (bit 2, <see cref="FirstLodRequest"/>).
	/// </summary>
	readonly int[][] meshletRequested;
	const int SharedIndices = 1 << 3;

	internal bool CanRewriteIndices( int mesh, int call ) => (System.Threading.Volatile.Read( ref meshletRequested[mesh][call] ) & SharedIndices) == 0;
	readonly SkinnedVertexBuffer[][] skinnedBuffers;
	readonly VertexCacheDraw?[][] vertexCacheDraws;
	readonly List<BufferHandle> buffers = new();

	// A pooled index hold also keeps the exact interval so its generated payloads can retire on a shared page.
	readonly List<(int Slot, int Bytes, uint FirstIndex, uint IndexCount)> pageRanges = new();

	// The materials its draws hold (BackendDevice.ModelMaterial), let go when it's freed
	readonly List<string> materialPaths = new();

	Dictionary<string, BackendTexture> morphTextures;
	ConditionalWeakTable<BackendMorphs, Dictionary<int, (float[] Delayed, float Time)>> delayedMorphs;

	/// <summary>The morph atlas texture held by this model from the first draw that needs it.</summary>
	internal BackendTexture MorphTexture( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		var textures = morphTextures ??= new( StringComparer.OrdinalIgnoreCase );
		if ( !textures.TryGetValue( path, out var texture ) ) textures[path] = texture = (BackendTexture)device.HoldTexture( path );
		return texture;
	}

	Dictionary<MorphSet, BackendTexture> runtimeMorphTextures;

	/// <summary>
	/// A mesh's morph atlas texture, held by this model from the first draw that needs it: a compiled one's from the content,
	/// or one made at run time baked from its deltas (<see cref="MorphSet.BakeAtlas"/>).
	/// </summary>
	internal BackendTexture MorphTexture( MorphSet set, string meshTexture )
	{
		if ( set.RuntimeAtlas is not { } atlas ) return MorphTexture( set.TextureAtlas ?? meshTexture );

		var textures = runtimeMorphTextures ??= new();
		if ( textures.TryGetValue( set, out var texture ) ) return texture;

		var texels = set.BakeAtlas();
		textures[set] = texture = (BackendTexture)device.CreateTexture( new TextureDesc
		{
			Width = atlas.Width,
			Height = atlas.Height,
			Depth = 1,
			Mips = 1,
			Samples = 1,
			Format = TextureFormat.RGBA16161616,
			Data = System.Runtime.InteropServices.MemoryMarshal.AsBytes( texels.AsSpan() ).ToArray(),
		}, $"{File.Name} morphs" );
		return texture;
	}

	/// <summary>Delayed morph weights by mesh index for this model and the given source.</summary>
	internal Dictionary<int, (float[] Delayed, float Time)> DelayedMorphs( BackendMorphs source )
		=> (delayedMorphs ??= new()).GetValue( source, static _ => new() );

	/// <summary>Whether this is the first ask for a draw's meshlets: a shadow view asks for a static mesh draw's once.</summary>
	internal bool FirstMeshletRequest( int mesh, int call )
		=> (uint)mesh < (uint)meshletRequested.Length && (uint)call < (uint)meshletRequested[mesh].Length && (System.Threading.Interlocked.Or( ref meshletRequested[mesh][call], 1 ) & 1) == 0;

	/// <inheritdoc/>
	internal override GeneratedLevels LevelsFor( in RenderMesh.Draw draw )
	{
		var (mesh, call) = (draw.Mesh, draw.DrawCall);
		if ( !device.MeshLods || device.LodStore is not { } store || File.LodCount > 1 || (uint)mesh >= (uint)draws.Length || (uint)call >= (uint)draws[mesh].Length ) return GeneratedLevels.None;
		if ( levels[mesh][call] is { } known ) return known;

		// A model made at run time, or a material that places its vertices itself, keeps its own mesh: its positions needn't
		// be its shape (a water surface's clipmap)
		if ( !GeneratesLevels || draw.Material?.PlacesVertices == true ) return levels[mesh][call] = GeneratedLevels.None;

		// A skinned mesh's draws, or a draw outside the GPU-driven pages, have none
		var geometry = draws[mesh][call];
		var sourceMesh = File.Meshes[mesh];
		if ( geometry.Pooled is not { } pooled || Animated( sourceMesh ) ) return levels[mesh][call] = GeneratedLevels.None;
		var streams = sourceMesh.DrawCalls[call].VertexBuffers;
		if ( streams.Count == 0 || !sourceMesh.VertexBuffers[streams[0].Buffer].IsVertexAligned( streams[0].Offset ) )
			return levels[mesh][call] = GeneratedLevels.None;

		var range = new Meshlets.MeshletStore.Range( pooled.IndexPageSlot, pooled.FirstIndex + (uint)draw.StartIndex, (uint)draw.IndexCount, geometry.BaseVertex );
		if ( FirstLodRequest( mesh, call, color: true ) && Meshlets.MeshletStore.SourceOf( this, mesh, call, pooled.IndexPage, pooled.IndexFormat ) is { } source )
			store.Request( range, source with { IndexBase = source.IndexBase + draw.StartIndex, VertexBase = source.VertexBase + geometry.BaseVertex }, color: true );
		if ( !store.TryGetLevels( range, out var placed, out var errors ) ) return GeneratedLevels.Pending;

		// Relative to the draw's index buffer, as its own start is: levels sit after the buffer's indices in its page
		var ranges = new (int StartIndex, int IndexCount)[placed.Length];
		for ( int k = 0; k < placed.Length; k++ ) ranges[k] = ((int)(placed[k].First - (pooled.FirstIndex)), (int)placed[k].Count);
		return levels[mesh][call] = placed.Length == 0 ? GeneratedLevels.None : new GeneratedLevels( ranges, errors );
	}

	/// <summary>Each draw's generated levels once known (<see cref="LevelsFor"/>).</summary>
	readonly GeneratedLevels[][] levels;

	/// <summary>
	/// Whether this is the first ask for a draw's generated levels, or the first by a colour pass (<paramref name="color"/>),
	/// which publishes them: a resident mesh draw asks once each way.
	/// </summary>
	internal bool FirstLodRequest( int mesh, int call, bool color )
	{
		if ( (uint)mesh >= (uint)meshletRequested.Length || (uint)call >= (uint)meshletRequested[mesh].Length ) return false;
		var bits = color ? 6 : 2;
		return (System.Threading.Interlocked.Or( ref meshletRequested[mesh][call], bits ) & bits) != bits;
	}

	/// <summary>The model as read.</summary>
	public ModelFile File { get; }

	/// <inheritdoc/>
	public override string Name => File.Name;

	/// <summary>
	/// Whether its draws may get generated levels: not a model made at run time (<c>Model.Builder</c>'s, which native draws
	/// whole), whose vertices may be cells a vertex stage places rather than positions (a water surface's clipmap).
	/// </summary>
	internal bool GeneratesLevels { get; }

	BackendModel( BackendDevice device, ModelFile file, bool generatesLevels, bool deferred = false )
	{
		this.device = device;
		File = file;
		GeneratesLevels = generatesLevels;
		draws = new DrawGeometry[file.Meshes.Count][];
		meshletRequested = new int[file.Meshes.Count][];
		levels = new GeneratedLevels[file.Meshes.Count][];
		skinnedBuffers = new SkinnedVertexBuffer[file.Meshes.Count][];
		vertexCacheDraws = new VertexCacheDraw?[file.Meshes.Count][];
		if ( deferred ) return;
		try
		{
			Make( file, 0, file.Meshes.Count );

			// Its buffers are on the GPU: the CPU copies go, and what reads one later (meshlets, levels, a trace) decodes it again
			file.ReleaseBuffers();
		}
		catch
		{
			// What it made so far goes back, or each retry of a model that can't be made keeps another copy
			Free();
			throw;
		}
	}

	/// <summary>
	/// Bytes of a mesh's index buffer <paramref name="buffer"/> its draws may get generated levels of (<see cref="Lods.LodStore"/>):
	/// draws of enough triangles in a model without LODs of its own. Its index page keeps room for their levels.
	/// </summary>
	static int LevelCandidateBytes( ModelFile file, ModelMesh mesh, int buffer )
	{
		if ( file.LodCount > 1 ) return 0;
		var size = mesh.IndexBuffers[buffer].Size;
		long bytes = 0;
		foreach ( var call in mesh.DrawCalls )
		{
			if ( call.IndexBuffer.Buffer == buffer && call.IndexCount / 3 >= Lods.LodConfig.Default.MinRangeTriangles ) bytes += (long)call.IndexCount * size;
		}

		return (int)Math.Min( bytes, (long)mesh.IndexBuffers[buffer].Count * size );
	}

	void Make( ModelFile file, int firstMesh, int end, Builder pending = null )
	{
		var gpu = device.Gpu;

		for ( int m = firstMesh; m < end; m++ )
		{
			var mesh = file.Meshes[m];
			var skinned = Animated( mesh );
			var positionStreams = device.PositionStreams && !skinned;
			mesh.ValidateRepackedVertexStreams( positionStreams );

			// Compute skinning reads each vertex buffer from its start and writes it into the mesh's block of
			// the cache (CRenderMesh's m_VBSizeOffsets). Check those reads before allocating GPU buffers.
			skinnedBuffers[m] = skinned ? new SkinnedVertexBuffer[mesh.VertexBuffers.Count] : [];
			if ( skinned )
			{
				var cacheOffset = 0;
				for ( int v = 0; v < skinnedBuffers[m].Length; v++ )
				{
					var source = mesh.VertexBuffers[v];
					skinnedBuffers[m][v] = SkinnedVertexBuffer.From( default, source, cacheOffset );
					cacheOffset += source.Count;
				}

				// Its vertex-cache draw's IDs are made here, not while a frame records.
				_ = device.VertexIds;
			}

			// Static meshes also go in the GPU-driven pages, when the device keeps them. Skinned ones keep buffers of their own,
			// which compute skinning reads from their start, each with a slot in the raw buffer array when the device draws
			// them GPU-driven (GpuDrivenSkinned), and their indices go in the index pages then. A buffer that gets no slot (the
			// array is nearly full, BackendDevice.RawBufferReserve) has its draws drawn classic, which bind it
			var tables = skinned ? null : device.GpuDrivenTables;
			var indexTables = skinned && device.GpuDrivenSkinned ? device.GpuDrivenTables : tables;
			var vertexBuffers = new (BufferHandle Buffer, long Offset, VertexLayout Layout, bool Compressed, int PageSlot)[mesh.VertexBuffers.Count];
			for ( int v = 0; v < vertexBuffers.Length; v++ )
			{
				vertexBuffers[v] = Upload( gpu, mesh.VertexBuffers[v], $"{file.Name} {mesh.Name} vertices {v}", skinned, tables, pending );
				if ( skinned )
				{
					skinnedBuffers[m][v] = skinnedBuffers[m][v] with { Buffer = vertexBuffers[v].Buffer };
					if ( indexTables is not null ) vertexBuffers[v].PageSlot = gpu.TryBindlessIndex( vertexBuffers[v].Buffer, out var slot, BackendDevice.RawBufferReserve ) ? Slotted( slot ) : device.NoteSkinnedWithoutSlot( file.Name );
				}
			}

			// Positions alone, for depth-only draws that read nothing else (skinned meshes draw depth from the vertex cache)
			var positions = new (BufferHandle Buffer, long Offset, int Slot)[vertexBuffers.Length];
			for ( int v = 0; v < vertexBuffers.Length; v++ )
			{
				positions[v] = (default, 0, -1);
				if ( positionStreams ) positions[v] = UploadPositions( gpu, mesh.VertexBuffers[v], $"{file.Name} {mesh.Name} positions {v}", tables, pending );
			}

			// Indices likewise: in a page of their size when the device keeps them, which the classic path binds too
			var indexBuffers = new (BufferHandle Buffer, long Offset, IndexFormat Format, BufferHandle Page, int PageSlot, uint PageFirst)[mesh.IndexBuffers.Count];
			for ( int i = 0; i < indexBuffers.Length; i++ )
			{
				var source = mesh.IndexBuffers[i];
				var data = source.Data;
				var format = source.Size == 4 ? IndexFormat.UInt32 : IndexFormat.UInt16;
				var levelBytes = indexTables is not null && !skinned && GeneratesLevels ? LevelCandidateBytes( file, mesh, i ) : 0;
				if ( indexTables is not null && indexTables.FitsIndexPage( data.Length, levelBytes ) )
				{
					var (page, slot, first) = pending is null ? indexTables.AddIndices( data, format, levelBytes ) : indexTables.ReserveIndices( data.Length, format, levelBytes );
					pending?.Add( page, first * (long)source.Size, data );
					pageRanges.Add( (slot, data.Length, first, (uint)source.Count) );
					indexBuffers[i] = (page, first * (long)source.Size, format, page, slot, first);
					continue;
				}

				var buffer = gpu.CreateBuffer( new BufferInfo { Size = Math.Max( data.Length, 4 ), Usage = BufferUsage.Index, Name = $"{file.Name} {mesh.Name} indices {i}" } );
				WriteOrQueue( pending, gpu, buffer, 0, data );
				buffers.Add( buffer );
				indexBuffers[i] = (buffer, 0, format, default, -1, 0);
			}

			draws[m] = new DrawGeometry[mesh.DrawCalls.Count];
			meshletRequested[m] = new int[mesh.DrawCalls.Count];
			if ( indexTables is not null ) MarkSharedIndices( mesh, meshletRequested[m] );
			levels[m] = new GeneratedLevels[mesh.DrawCalls.Count];
			vertexCacheDraws[m] = new VertexCacheDraw?[mesh.DrawCalls.Count];
			var firstVertexId = 0;
			for ( int d = 0; d < mesh.DrawCalls.Count; d++ )
			{
				var call = mesh.DrawCalls[d];

				// A draw of nothing (an empty mesh's) has no geometry, and isn't drawn (Create)
				if ( call.IndexCount <= 0 )
				{
					firstVertexId += call.VertexCount;
					continue;
				}

				// One vertex stream: every compiled draw binds one buffer (the second stream is Borealis's instance ids)
				var (vertexIndex, vertexOffset) = call.VertexBuffers.Count > 0 ? call.VertexBuffers[0] : (0, 0);
				var vertices = vertexBuffers[vertexIndex];
				var (indexIndex, indexOffset) = call.IndexBuffer;
				var indices = indexBuffers[indexIndex];

				// The positions-only copy: in the GPU-driven pages when the model's there, so both paths read the same bytes
				var position = positions[vertexIndex];
				var positionOffset = position.Offset + vertexOffset / Math.Max( vertices.Layout.Stride, 1 ) * PositionStride;

				// A skinned draw's record reads its blend indices, for one-weight skinning in the vertex shader; its draw from
				// the vertex cache has a record of its own (below). Neither has a positions-only copy: its positions aren't
				// where they're drawn
				PooledGeometry? pooled = null;
				var vertexSource = mesh.VertexBuffers[vertexIndex];
				var vertexCount = (int)(((long)vertexSource.Count * vertexSource.Stride - vertexOffset) / Math.Max( vertices.Layout.Stride, 1 ));
				if ( indexTables is not null && indices.Page.IsValid && vertices.PageSlot >= 0 )
				{
					var record = indexTables.Geometry( vertices.PageSlot, vertices.Offset + vertexOffset, vertices.Layout, vertexCount );
					if ( record != 0 )
					{
						var positionsRecord = position.Slot >= 0 ? indexTables.Geometry( position.Slot, positionOffset, device.Layout( PositionLayout ), vertexCount ) : 0u;
						var indexSize = indices.Format == IndexFormat.UInt32 ? 4 : 2;
						pooled = new PooledGeometry( record, indices.Page, indices.PageSlot, indices.PageFirst + (uint)(indexOffset / indexSize), indices.Format, positionsRecord, vertexCount );
					}
				}

				draws[m][d] = new DrawGeometry( vertices.Buffer, vertices.Offset + vertexOffset, indices.Buffer, indices.Offset + indexOffset, indices.Format, call.BaseVertex, vertices.Layout, !vertices.Compressed, pooled );
				if ( position.Buffer.IsValid )
				{
					draws[m][d] = draws[m][d] with
					{
						Positions = position.Buffer,
						PositionOffset = positionOffset,
						PositionLayout = device.Layout( PositionLayout ),
					};
				}

				// From the cache: vertex ids from the draw's first vertex among the mesh's draws, and from its buffer's block
				// GPU-driven, the same ids through its geometry record (GpuDrivenTables.VertexCacheGeometry)
				if ( skinned )
				{
					var cacheLayout = device.Layout( new VertexLayout( vertices.Layout.Stride, vertices.Layout.Fields, vertexCache: true ) );
					var cacheVertex = skinnedBuffers[m][vertexIndex].CacheOffset;
					var cachePooled = pooled is { } p && indexTables.VertexCacheGeometry( vertices.PageSlot, vertices.Offset + vertexOffset, vertices.Layout, vertexCount, firstVertexId, cacheVertex ) is var cacheRecord and not 0
						? p with { GeometryRecord = cacheRecord }
						: (PooledGeometry?)null;
					vertexCacheDraws[m][d] = new VertexCacheDraw( draws[m][d] with { Layout = cacheLayout, Pooled = cachePooled }, firstVertexId, cacheVertex );
				}

				firstVertexId += call.VertexCount;
			}
		}
	}

	/// <summary>A model under construction: lay out one mesh at a time, then record its buffers in bands before publishing it.</summary>
	internal sealed class Builder : IDisposable
	{
		BackendModel geometry;
		int next;
		readonly List<UploadRange> uploads = [];
		int uploadAt, byteAt;

		record struct UploadRange( BufferHandle Buffer, long Offset, byte[] Data, int Length, bool Pooled );

		public Builder( BackendDevice device, ModelFile file, bool generateLevels )
			=> geometry = new BackendModel( device, file, generateLevels, deferred: true );

		public bool Ready => uploads.Count == 0 && next == geometry.File.Meshes.Count;

		public void Add( BufferHandle buffer, long offset, byte[] data, int length = -1, bool pooled = false )
		{
			length = length < 0 ? data.Length : length;
			if ( length != 0 ) uploads.Add( new( buffer, offset, data, length, pooled ) );
		}

		public long NextUploadBytes( long room )
		{
			if ( uploads.Count == 0 )
				return Animated( geometry.File.Meshes[next] ) && !geometry.device.VertexIdsCreated ? BackendDevice.MaxVertexIds * sizeof( float ) : 0;
			var remaining = uploads[uploadAt].Length - byteAt;
			var limit = Math.Min( room, 1 << 20 );
			if ( remaining <= limit ) return remaining;
			var bytes = limit & ~3L;
			return bytes > 0 ? bytes : Math.Min( remaining, 4 );
		}

		public void Step( int bytes )
		{
			if ( uploads.Count == 0 )
			{
				geometry.Make( geometry.File, next, next + 1, this );
				next++;
				return;
			}

			ref var item = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan( uploads )[uploadAt];
			geometry.device.Gpu.WriteBuffer( item.Buffer, item.Data.AsSpan( byteAt, bytes ), item.Offset + byteAt );
			byteAt += bytes;
			if ( byteAt < item.Length ) return;
			FreeScratch( ref item );
			if ( ++uploadAt < uploads.Count )
			{
				byteAt = 0;
				return;
			}
			uploads.Clear();
			uploadAt = byteAt = 0;
		}

		void FreeScratch( ref UploadRange item )
		{
			if ( item.Pooled ) geometry.device.Scratch.Return( item.Data );
			item = default;
		}

		public RenderMesh Complete<T>( ulong meshGroups, bool drawFastPath, T source, Func<T, int, int, GpuMaterial> runtimeMaterial )
		{
			geometry.File.ReleaseBuffers();
			var mesh = Create( geometry, geometry.device, geometry.File, meshGroups, 0, drawFastPath, source, runtimeMaterial );
			geometry = null;
			return mesh;
		}

		public void Dispose()
		{
			if ( geometry is null ) return;
			foreach ( ref var item in System.Runtime.InteropServices.CollectionsMarshal.AsSpan( uploads ) ) FreeScratch( ref item );
			uploads.Clear();
			geometry.Free();
		}
	}

	static void WriteOrQueue( Builder pending, Device gpu, BufferHandle buffer, long offset, byte[] data )
	{
		if ( data.Length == 0 ) return;
		if ( pending is null ) gpu.WriteBuffer( buffer, data, offset );
		else pending.Add( buffer, offset, data );
	}

	// A runtime meshlet rewrite can change a classic draw that references part of the same index interval.
	static void MarkSharedIndices( ModelMesh mesh, Span<int> flags )
	{
		if ( flags.Length < 2 ) return;
		var ranges = new List<(int Buffer, long Start, long End, int Draw)>( flags.Length );
		for ( int d = 0; d < flags.Length; d++ )
		{
			var call = mesh.DrawCalls[d];
			if ( call.IndexCount <= 0 ) continue;
			var (buffer, offset) = call.IndexBuffer;
			var size = mesh.IndexBuffers[buffer].Size;
			var start = offset + (long)call.StartIndex * size;
			ranges.Add( (buffer, start, start + (long)call.IndexCount * size, d) );
		}

		ranges.Sort();
		var previous = (Buffer: -1, End: 0L, Draw: 0);
		foreach ( var range in ranges )
		{
			if ( previous.Buffer == range.Buffer && previous.End > range.Start )
			{
				flags[previous.Draw] |= SharedIndices;
				flags[range.Draw] |= SharedIndices;
				if ( previous.End >= range.End ) continue;
			}

			previous = (range.Buffer, range.End, range.Draw);
		}
	}

	// Slots of the raw buffer array its skinned vertex buffers hold, freed with them
	int slots;

	int Slotted( int slot )
	{
		slots++;
		device.NoteSkinnedSlots( 1 );
		return slot;
	}

	/// <summary>
	/// A vertex buffer on the GPU, and where it starts there: in a GPU-driven page when <paramref name="tables"/> is given,
	/// which both paths draw from, else a buffer of its own. Normals in the older
	/// 8:8:8:8 encoding are repacked as 10:10:10:2, as native does for shaders that decode it (every s&amp;box shader that
	/// reads <c>UncompressedTangentFrame</c>). Skinned meshes' buffers are storage buffers too, which compute skinning reads.
	/// </summary>
	(BufferHandle Buffer, long Offset, VertexLayout Layout, bool Compressed, int PageSlot) Upload( Device gpu, MeshVertexBuffer source, string name, bool storage, GpuDrivenTables tables, Builder pending )
	{
		var data = source.Data;
		var fields = new List<VertexLayout.Field>();
		foreach ( var field in source.Fields )
		{
			var format = field.Format;
			if ( string.Equals( field.Semantic, "NORMAL", StringComparison.OrdinalIgnoreCase ) && format == ColorFormat.R8G8B8A8_UNORM )
			{
				data = (byte[])data.Clone();
				format = TangentFrame.RepackLegacy( data, source.Count, source.Stride, field.Offset );
			}

			if ( field.Usage is not { } semantic || (field with { Format = format }).VertexFormat is not { } vertexFormat || field.PerInstance ) continue;
			fields.Add( new VertexLayout.Field( semantic, field.SemanticIndex, vertexFormat, field.Offset ) );
		}

		var layout = device.Layout( new VertexLayout( source.Stride, fields.ToArray() ) );

		// In a GPU-driven page, which the classic path binds too: one copy for both
		if ( tables is not null && tables.FitsVertexPage( data.Length ) )
		{
			var (page, offset, slot) = pending is null ? tables.AddVertexStream( data ) : tables.ReserveVertexStream( data.Length );
			pending?.Add( page, offset, data );
			pageRanges.Add( (slot, data.Length, 0, 0) );
			return (page, offset, layout, source.CompressedTangentFrame, slot);
		}

		var buffer = gpu.CreateBuffer( new BufferInfo { Size = Math.Max( data.Length, 4 ), Usage = storage ? BufferUsage.Vertex | BufferUsage.Storage : BufferUsage.Vertex, Name = name } );
		WriteOrQueue( pending, gpu, buffer, 0, data );
		buffers.Add( buffer );
		return (buffer, 0, layout, source.CompressedTangentFrame, -1);
	}

	internal const int PositionStride = 12;
	internal static readonly VertexLayout PositionLayout = new( PositionStride, [new VertexLayout.Field( VertexSemantic.Position, 0, VertexFormat.Float3, 0 )] );

	/// <summary>
	/// A vertex buffer's positions as three floats each, or nothing when it has none: in a GPU-driven vertex page when
	/// <paramref name="tables"/> is given (one copy for both paths, with its slot), else a buffer of its own.
	/// </summary>
	(BufferHandle Buffer, long Offset, int Slot) UploadPositions( Device gpu, MeshVertexBuffer source, string name, GpuDrivenTables tables, Builder pending )
	{
		if ( source.Find( "POSITION" ) is not { } field || source.Count == 0 ) return (default, 0, -1);

		// Written into pooled scratch, copied to the GPU from there
		var length = source.Count * PositionStride;
		var scratch = device.Scratch.Rent<byte>( length );
		try
		{
			var data = scratch.AsSpan( 0, length );
			if ( field.Format == ColorFormat.R32G32B32_FLOAT && source.Stride >= field.Offset + PositionStride )
			{
				// Float3 positions (nearly every model): copied as they are, without decoding each vertex
				var from = source.Data.AsSpan();
				for ( int v = 0; v < source.Count; v++ ) from.Slice( v * source.Stride + field.Offset, PositionStride ).CopyTo( data[(v * PositionStride)..] );
			}
			else
			{
				var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( data );
				for ( int v = 0; v < source.Count; v++ )
				{
					var p = source.Read( field, v );
					floats[v * 3] = p.X;
					floats[v * 3 + 1] = p.Y;
					floats[v * 3 + 2] = p.Z;
				}
			}

			System.Threading.Interlocked.Add( ref device.PositionStreamBytes, length );
			if ( tables is not null && tables.FitsVertexPage( length ) )
			{
				var placed = pending is null ? tables.AddVertexStream( data ) : tables.ReserveVertexStream( length );
				if ( pending is not null )
				{
					pending.Add( placed.Buffer, placed.Offset, scratch, length, pooled: true );
					scratch = null;
				}
				pageRanges.Add( (placed.Slot, length, 0, 0) );
				return placed;
			}

			var buffer = gpu.CreateBuffer( new BufferInfo { Size = length, Usage = BufferUsage.Vertex, Name = name } );
			if ( pending is null ) gpu.WriteBuffer( buffer, data );
			else
			{
				pending.Add( buffer, 0, scratch, length, pooled: true );
				scratch = null;
			}
			buffers.Add( buffer );
			return (buffer, 0, -1);
		}
		finally
		{
			if ( scratch is not null ) device.Scratch.Return( scratch );
		}
	}

	DrawGeometry IBackendGeometry.For( int mesh, int drawCall ) => draws[mesh][drawCall];

	SkinnedVertexBuffer[] ISkinnedGeometry.SkinnedBuffers( int mesh ) => (uint)mesh < (uint)skinnedBuffers.Length ? skinnedBuffers[mesh] : [];

	VertexCacheDraw? ISkinnedGeometry.VertexCacheFor( int mesh, int drawCall ) => vertexCacheDraws[mesh][drawCall];

	// The device frame (Device.FrameNumber) a draw or skinning dispatch last recorded it in, or -1
	long lastUsedFrame = -1;

	/// <summary>
	/// The device frame (<see cref="Device.FrameNumber"/>) a draw or skinning dispatch last recorded it in, or -1: the device
	/// doesn't free a model something drew after its last holder let it go (<see cref="BackendDevice.ReleaseModel"/>).
	/// </summary>
	internal long LastUsedFrame => System.Threading.Volatile.Read( ref lastUsedFrame );

	bool IBackendGeometry.Use() => Use();

	internal bool Use()
	{
		if ( Freed ) return false;

		// Written once a frame: draws of it on every recording thread read the same value after that
		var frame = (long)device.Gpu.FrameNumber;
		if ( System.Threading.Volatile.Read( ref lastUsedFrame ) != frame ) System.Threading.Volatile.Write( ref lastUsedFrame, frame );
		return true;
	}

	/// <summary>
	/// What native's model gives Borealis to skin a mesh with (<c>RenderTools.GetModelMeshSkinning</c>): its bones' inverse bind poses
	/// and the model bones they are, its weights per vertex and its vertices across its buffers. Null when it isn't skinned,
	/// or has no bone table, as native writes nothing for a mesh without one.
	/// </summary>
	static RenderMesh.MeshSkin Skin( ModelFile file, int mesh )
	{
		var source = file.Meshes[mesh];

		// A rigid mesh that morphs (a model built in code without bones) skins with no weights: by its object's transform
		if ( !source.IsSkinned )
		{
			return Morphs( source ) ? new RenderMesh.MeshSkin { VertexCount = source.VertexBuffers.Sum( x => x.Count ), InverseBindPoses = [], MasterBones = [], Morphs = true } : null;
		}

		int[] masters;
		try
		{
			masters = file.MeshBoneToModelBone( mesh );
		}
		catch ( System.IO.InvalidDataException )
		{
			return null;
		}

		return new RenderMesh.MeshSkin
		{
			BlendWeightCount = source.BoneWeightCount,
			VertexCount = source.VertexBuffers.Sum( x => x.Count ),
			InverseBindPoses = source.Bones.Select( x => Affine( x.InverseBindPose ) ).ToArray(),
			MasterBones = masters,
			Morphs = Morphs( source ),
		};
	}

	/// <summary>Whether a mesh has morphs its flex rules can weight.</summary>
	static bool Morphs( ModelMesh mesh ) => mesh.Morphs is { FlexDescs.Count: > 0, Controllers.Count: > 0 };

	/// <summary>
	/// Whether a mesh is animated on the GPU, skinned into the vertex cache: it has bones, or morphs (a rigid one skins with
	/// no weights). Its buffers are its own, as compute skinning reads them.
	/// </summary>
	static bool Animated( ModelMesh mesh ) => mesh.IsSkinned || Morphs( mesh );

	/// <summary>A row-vector affine matrix as <c>matrix3x4_t</c>: rows of the transposed rotation, translation in w.</summary>
	static Matrix3x4 Affine( in System.Numerics.Matrix4x4 m ) => new()
	{
		Row0 = new Vector4( m.M11, m.M21, m.M31, m.M41 ),
		Row1 = new Vector4( m.M12, m.M22, m.M32, m.M42 ),
		Row2 = new Vector4( m.M13, m.M23, m.M33, m.M43 ),
	};

	/// <summary>
	/// Load a compiled model from <paramref name="device"/>'s content and make the mesh Borealis draws: per LOD, the draws
	/// of every mesh that draws at it and is in <paramref name="meshGroups"/> (by default the model's default mesh groups),
	/// with materials from <paramref name="materialGroup"/>. Null if the model isn't built.
	/// </summary>
	public static RenderMesh Load( BackendDevice device, string path, ulong? meshGroups = null, int materialGroup = 0 )
	{
		if ( device.Content.TryRead( path ) is not { } data ) return null;
		return Create( device, ModelFile.Read( data, device.Content.TryRead, () => device.Content.TryRead( path ) ), meshGroups, materialGroup );
	}

	/// <summary>
	/// Make the mesh Borealis draws from a model already read (see <see cref="Load"/>). <paramref name="drawFastPath"/> takes
	/// each draw's depth fast path from its own flag (<c>m_bUseShadowFastPath</c>) as well as its material, as native's mesh
	/// system sets it for a model made at run time (a water surface, which moves its vertices in its vertex shader, has it off).
	/// Without <paramref name="generateLevels"/> its draws get no generated levels (<see cref="GeneratesLevels"/>).
	/// </summary>
	public static RenderMesh Create( BackendDevice device, ModelFile file, ulong? meshGroups = null, int materialGroup = 0, bool drawFastPath = false, bool generateLevels = true )
		=> Create<object>( device, file, meshGroups, materialGroup, drawFastPath, generateLevels, null, null );

	internal static RenderMesh Create<T>( BackendDevice device, ModelFile file, ulong? meshGroups, int materialGroup, bool drawFastPath, bool generateLevels,
		T source, Func<T, int, int, GpuMaterial> runtimeMaterial )
	{
		var geometry = new BackendModel( device, file, generateLevels );
		try
		{
			return Create( geometry, device, file, meshGroups, materialGroup, drawFastPath, source, runtimeMaterial );
		}
		catch
		{
			// Its buffers, page ranges and the materials it took so far go back, so a retry doesn't keep another copy
			geometry.Free();
			throw;
		}
	}

	static RenderMesh Create<T>( BackendModel geometry, BackendDevice device, ModelFile file, ulong? meshGroups, int materialGroup, bool drawFastPath,
		T source, Func<T, int, int, GpuMaterial> runtimeMaterial )
	{
		var mask = meshGroups ?? file.DefaultMeshGroupMask;
		var lods = new RenderMesh.Draw[file.LodCount][];

		for ( int lod = 0; lod < lods.Length; lod++ )
		{
			var list = new List<RenderMesh.Draw>();
			for ( int m = 0; m < file.Meshes.Count; m++ )
			{
				var mesh = file.Meshes[m];
				if ( !file.DrawsAtLod( m, lod ) || (mesh.MeshGroupMask & mask) == 0 ) continue;
				// The bridge's runtime material overlay matches only draws present at LOD 0, including when those draws are reused at other LODs.
				bool usesRuntimeMaterial = runtimeMaterial is not null && file.DrawsAtLod( m, 0 );

				for ( int d = 0; d < mesh.DrawCalls.Count; d++ )
				{
					var call = mesh.DrawCalls[d];

					// An empty mesh's draws draw nothing: they aren't drawn
					if ( call.IndexCount <= 0 ) continue;

					var allowsFastPath = !drawFastPath || (call.Flags & MeshDrawFlags.ShadowFastPath) != 0;
					var material = usesRuntimeMaterial ? runtimeMaterial( source, m, d ) : null;
					// A replacement may rule out the fast path, but may not enable it if the serialized material wouldn't.
					var borrowed = material is not null && (!allowsFastPath || !material.ShadowFastPath || RenderMesh.IsTranslucent( material ) || RenderMesh.IsAlphaTest( material ));
					if ( !borrowed )
					{
						var materialPath = file.MaterialFor( call.Material, materialGroup );
						material = device.ModelMaterial( materialPath );
						geometry.materialPaths.Add( materialPath );
					}

					// The passes its draws will use, so its program guesses their parts alone: skinned meshes draw from the vertex
					// cache (or classic, one-weight), the rest as static geometry, lightmapped too where the draw call can be (an
					// object without a lightmap of its own draws it plain)
					if ( !borrowed && material is SurfaceMaterial surface )
					{
						var kinds = Animated( mesh ) ? SurfaceDrawKinds.Skinned | SurfaceDrawKinds.Dynamic : (call.Flags & MeshDrawFlags.BakedLightingFromLightmap) != 0 ? SurfaceDrawKinds.StaticLightmapped | SurfaceDrawKinds.Static : SurfaceDrawKinds.Static;
						device.Surfaces.NoteMaterial( surface.Shader, surface.RenderState, kinds );
						surface.PassesNoted = true;
					}
					var translucent = RenderMesh.IsTranslucent( material );
					var alphaTest = RenderMesh.IsAlphaTest( material );
					var callFastPath = allowsFastPath;
					var fastPath = !borrowed && callFastPath && !translucent && !alphaTest && material is { ShadowFastPath: true };
					Vector3? tint = call.Tint == System.Numerics.Vector3.One ? null : new Vector3( call.Tint.X, call.Tint.Y, call.Tint.Z );
					var lightmapped = (call.Flags & MeshDrawFlags.BakedLightingFromLightmap) != 0;
					var vertexLit = (call.Flags & MeshDrawFlags.BakedLightingFromVertexStream) != 0;
					list.Add( new RenderMesh.Draw( m, d, call.StartIndex, call.IndexCount, call.VertexCount, (int)call.Primitive, material, translucent, alphaTest, fastPath, lightmapped, tint, call.UvDensity, callFastPath ) { VertexLit = vertexLit } );
				}
			}

			lods[lod] = list.ToArray();
		}

		var bounds = new BBox( new Vector3( file.Mins.X, file.Mins.Y, file.Mins.Z ), new Vector3( file.Maxs.X, file.Maxs.Y, file.Maxs.Z ) );
		var renderMesh = new RenderMesh( geometry, bounds, lods, file.LodSwitchDistances.ToArray() );

		// Skinning, and the bind pose in the model's space, where an object with no bones of its own is posed
		var skins = new RenderMesh.MeshSkin[file.Meshes.Count];
		for ( int m = 0; m < skins.Length; m++ ) skins[m] = Skin( file, m );
		var bindPose = file.Skeleton.BindPose().Select( x => Affine( x ) ).ToArray();
		renderMesh.SetSkinning( skins, bindPose );
		return renderMesh;
	}

	/// <summary>Whether <see cref="Free"/> has run: a model made at run time that was freed this way is made again if asked for.</summary>
	public bool Freed => freed;

	volatile bool freed;

	/// <summary>
	/// Free its buffers, materials and morph resources, once the GPU is done with them; otherwise they go with the device.
	/// Again does nothing. From then on it draws and skins nothing (<see cref="IBackendGeometry.Use"/>), and nothing it
	/// keeps names its buffers or pages: a draw recorded after they were destroyed would bind them through a cached set.
	/// </summary>
	public void Free()
	{
		freed = true;
		for ( int m = 0; m < draws.Length; m++ )
		{
			if ( draws[m] is { } meshDraws ) Array.Clear( meshDraws );
			if ( vertexCacheDraws[m] is { } cacheDraws ) Array.Clear( cacheDraws );
			skinnedBuffers[m] = [];
		}

		foreach ( var buffer in buffers ) device.Gpu.Destroy( buffer );
		buffers.Clear();
		device.NoteSkinnedSlots( -slots );
		slots = 0;
		if ( device.GpuDrivenTables is { } tables )
		{
			foreach ( var (slot, bytes, first, count) in pageRanges ) tables.ReleaseRange( slot, bytes, first, count );
		}

		pageRanges.Clear();
		foreach ( var path in materialPaths ) device.ReleaseModelMaterial( path );
		materialPaths.Clear();
		if ( morphTextures is not null ) device.ReleaseTextures( morphTextures.Keys );
		morphTextures = null;
		if ( runtimeMorphTextures is not null )
		{
			foreach ( var texture in runtimeMorphTextures.Values ) texture.Dispose();
		}

		runtimeMorphTextures = null;
		delayedMorphs = null;
	}
}
