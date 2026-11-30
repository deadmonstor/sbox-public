using Borealis.Gpu;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// Normals and object motion from the visibility ids (<see cref="BackendDevice.IdsNormals"/>, <see cref="BackendDevice.ObjectMotionIds"/>;
/// docs/reference/borealis-gpu-driven.md, "Normals from the ids", "Object motion from the ids"): after a view's depth prepass,
/// <c>borealis_ids_normals_cs</c> finds each pixel's object, and its triangle, from its id and writes what the frame asked for.
/// </summary>
internal sealed partial class BackendContext
{
	/// <summary><c>borealis_ids_normals_cs</c>'s <c>BorealisIdsNormals_t</c> (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct IdsNormalsConstants
	{
		/// <summary>The viewport's size and its corner in the ids and depth targets.</summary>
		public uint Width, Height, OffsetX, OffsetY;

		/// <summary>
		/// The corner runs' bindless slot (uint.MaxValue for none), how many calls the table holds at most, and whether the
		/// owner depth holds this frame's owners (object motion only where the depth is still theirs; 0: none).
		/// </summary>
		public uint Corners, Calls, Owner, Pad1;

		/// <summary>The depth range the view draws into, and sample 0's place in its pixel.</summary>
		public System.Numerics.Vector4 Sample;

		/// <summary>Clip to world, a row per world coordinate.</summary>
		public System.Numerics.Vector4 WorldX, WorldY, WorldZ, WorldW;
	}

	ShaderAttributes idsNormalsAttributes;
	byte[] idsNormalsConstants, idsNormalsTables;

	/// <inheritdoc/>
	internal override bool IdsNormalsReady( object view ) => device.ResolvesIds && device.ExistingVisibility( view ) is { } visibility && IdsNormalsReady( visibility );

	/// <inheritdoc/>
	internal override void WantObjectMotion( object view ) => device.WantObjectMotion( view );

	// The ids alive too: a child view drawn inside another's frame (water's refraction) was seen with its ids target gone
	// after its clear (idsfx note), which the resolve then leaves to depth
	bool IdsNormalsReady( BackendDevice.VisibilityView visibility ) => visibility.ClearedFrame == device.GpuDrivenFrame && visibility.Resolves && visibility.IdsReady && visibility.IdsCalls.IsValid && Gpu.IsAlive( visibility.Ids ) && Gpu.IsAlive( visibility.IdsCalls );

	/// <summary>
	/// Sample 0's place in its pixel, as Vulkan's standard sample locations put it for <paramref name="samples"/>: the ids and
	/// depth the resolve reads are sample 0's (as the depth chain's first mip is).
	/// </summary>
	internal static System.Numerics.Vector2 FirstSample( int samples ) => samples switch
	{
		2 => new( 0.75f, 0.75f ),
		4 => new( 0.375f, 0.125f ),
		8 => new( 0.5625f, 0.3125f ),
		16 => new( 0.5625f, 0.5625f ),
		_ => new( 0.5f, 0.5f ),
	};

	/// <inheritdoc/>
	internal override bool ResolveIdsNormals( object view, GpuTexture depth, GpuTexture target, GpuTexture motion, GpuBuffer previousTransforms, in System.Numerics.Matrix4x4 worldToClip, Rect viewport, float minZ, float maxZ )
	{
		if ( recording is null || depth is not BackendTexture depthTexture ) return false;
		var output = target as BackendTexture;
		var motionOutput = motion as BackendTexture;
		var previous = previousTransforms?.Resource as BackendBuffer;
		if ( motionOutput is not null && previous is null ) motionOutput = null;
		if ( output is null && motionOutput is null ) return false;
		if ( !device.ResolvesIds || device.ExistingVisibility( view ) is not { } visibility || !IdsNormalsReady( visibility ) )
		{
			System.Threading.Interlocked.Increment( ref device.IdsNormalsSkipped );
			return false;
		}

		// Object motion only where it can be checked against the depth that won (the owner depth this frame's calls write, its
		// frame's own request): otherwise zeros, the camera's motion, written here when the normals are resolved anyway, as the
		// layer only clears what a failed resolve leaves
		if ( motionOutput is not null && (!visibility.Motion || visibility.OwnerFrame != device.GpuDrivenFrame || !visibility.OwnerDepth.IsValid) )
		{
			if ( output is not null ) ClearTexture( motionOutput, Color.Transparent );
			motionOutput = null;
		}

		if ( output is null && motionOutput is null )
		{
			System.Threading.Interlocked.Increment( ref device.IdsNormalsSkipped );
			return false;
		}

		if ( device.IdsNormalsShader is not { } shader || !System.Numerics.Matrix4x4.Invert( worldToClip, out var clipToWorld ) ) return false;

		var r = recording;
		var tables = device.GpuDrivenTables;
		var slots = tables.Slots;
		var corners = device.MeshletStore?.CornerSlotCovering( tables.DrawRecords ) ?? -1;
		var timer = device.PassTimer;
		var (name, end) = output is null ? ("Ids object motion", "end Ids object motion") : motionOutput is null ? ("Ids normals", "end Ids normals") : ("Ids normals and motion", "end Ids normals and motion");
		var scope = timer?.Begin( r.List, name, PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( name );

		// The depth and the output in their layouts, then the ids (left readable by the last call's mark) and the calls' table
		// (written by transfers) after their writers
		Barrier( depthTexture, ImageLayout.ShaderRead );
		if ( output is not null ) Barrier( output, ImageLayout.General );
		if ( motionOutput is not null ) Barrier( motionOutput, ImageLayout.General );
		r.List.Barrier( PipelineStage.ColorTargetOutput | PipelineStage.ComputeShader | PipelineStage.Transfer, MemoryAccess.ColorTargetWrite | MemoryAccess.ShaderWrite | MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );

		var (width, height) = ((int)viewport.Width, (int)viewport.Height);
		var first = FirstSample( visibility.Samples );
		var m = clipToWorld;
		idsNormalsConstants ??= new byte[Marshal.SizeOf<IdsNormalsConstants>()];
		MemoryMarshal.Write( idsNormalsConstants, new IdsNormalsConstants
		{
			Width = (uint)width,
			Height = (uint)height,
			OffsetX = (uint)Math.Max( (int)viewport.Left, 0 ),
			OffsetY = (uint)Math.Max( (int)viewport.Top, 0 ),
			Corners = corners >= 0 ? (uint)corners : uint.MaxValue,
			// The whole table, which is zeros past the frame's last call: a frame recorded in parallel can record this before its
			// prepass has counted its calls (IdsCallCount), and the resolve then found none
			Calls = BackendDevice.VisibilityView.MaxIdsCalls,
			Owner = motionOutput is not null ? 1u : 0u,
			Sample = new System.Numerics.Vector4( minZ, maxZ, first.X, first.Y ),
			WorldX = new System.Numerics.Vector4( m.M11, m.M21, m.M31, m.M41 ),
			WorldY = new System.Numerics.Vector4( m.M12, m.M22, m.M32, m.M42 ),
			WorldZ = new System.Numerics.Vector4( m.M13, m.M23, m.M33, m.M43 ),
			WorldW = new System.Numerics.Vector4( m.M14, m.M24, m.M34, m.M44 ),
		} );

		cullDrawer ??= new ShaderDrawer( device );
		var attributes = idsNormalsAttributes ??= new ShaderAttributes();
		attributes.Clear();
		attributes.Set( "BorealisIdsCalls", visibility.IdsCalls );
		attributes.SetData( "BorealisIdsNormals_t", idsNormalsConstants );
		attributes.SetCombo( "D_IDS_SORT_CALLS", 1 );
		var sorted = !FailIdsResolve && cullDrawer.Dispatch( r.List, shader, attributes, BackendDevice.VisibilityView.MaxIdsCalls, 1, 1 );
		if ( sorted )
			r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead );
		attributes.SetCombo( "D_IDS_SORT_CALLS", 0 );
		attributes.Set( "BorealisIdsCallsSorted", sorted ? 1 : 0 );
		attributes.Set( "BorealisIds", visibility.Ids );
		attributes.Set( "BorealisIdsDepth", depthTexture.Handle );
		if ( output is not null ) attributes.Set( "BorealisIdsNormalsOut", output.Handle );
		if ( motionOutput is not null )
		{
			attributes.Set( "BorealisObjectMotionOut", motionOutput.Handle );
			attributes.Set( "BorealisPrevTransformBuffer", previous.Handle );
			attributes.Set( "BorealisIdsOwner", visibility.OwnerDepth );
		}

		attributes.Set( "g_TransformBuffer", LentInstances.Transforms );
		attributes.SetCombo( "D_MSAA", visibility.Samples > 1 ? 1 : 0 );
		attributes.SetCombo( "D_IDS_NORMALS", output is null ? 0 : 1 );
		attributes.SetCombo( "D_OBJECT_MOTION", motionOutput is null ? 0 : 1 );
		idsNormalsTables ??= new byte[Marshal.SizeOf<GpuDrivenConstants>()];
		MemoryMarshal.Write( idsNormalsTables, new GpuDrivenConstants { Draws = (uint)slots.Draws, Geometry = (uint)slots.Geometry, Materials = (uint)slots.Materials, Lighting = (uint)slots.Lighting } );
		attributes.SetData( "BorealisGpuDriven_t", idsNormalsTables );
		// A variant without compute bytecode dispatches nothing: the layer clears what it asked for, as for no ids
		if ( FailIdsResolve || !cullDrawer.Dispatch( r.List, shader, attributes, width, height, 1 ) )
		{
			System.Threading.Interlocked.Increment( ref device.IdsNormalsSkipped );
			r.List.Marker( end );
			timer?.End( r.List, scope );
			return false;
		}

		if ( output is not null ) System.Threading.Interlocked.Increment( ref device.IdsNormalsResolved );
		if ( motionOutput is not null ) System.Threading.Interlocked.Increment( ref device.ObjectMotionResolved );

		r.List.Marker( end );
		timer?.End( r.List, scope );
		return true;
	}

	/// <summary>For the tests: the resolve dispatches nothing, as a variant without compute bytecode doesn't.</summary>
	internal static bool FailIdsResolve { get; set; }

	/// <summary>For the tests: calls write no owner depth, as one that can't does.</summary>
	internal static bool SkipOwnerDepth { get; set; }

}
