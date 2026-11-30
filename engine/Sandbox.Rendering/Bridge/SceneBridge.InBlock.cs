using Borealis.Backend;
using Vk = Borealis.Gpu;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// Texture and bitmap renders on Borealis.Gpu asked for inside an engine render block that isn't one of Borealis's frames (a
/// camera's UI stages, a panel's drawing, a command list run on its own), or with a depth target of the caller's outside a
/// frame. They render as a child view renders: in a frame of their own, prepared, recorded and submitted now, without the
/// camera's stages, at the camera's exposure. What the block draws after reads them through its engine textures, so the
/// result is copied into those in the block.
/// </summary>
internal sealed partial class SceneBridge
{
	[ThreadStatic] static bool warnedDepthCopy;

	/// <summary>
	/// Render <paramref name="camera"/> into <paramref name="target"/> (and <paramref name="depthTarget"/>) from inside a render
	/// block on <paramref name="gpu"/>, as a child view, then copy what it drew into the engine textures in the block.
	/// </summary>
	bool RenderInBlock( BorealisGpuRenderBackend gpu, SceneCamera camera, in ViewSetup setup, Texture target, Texture depthTarget, out ViewData viewData )
	{
		viewData = default;
		if ( !RenderCapture( camera, setup, target, depthTarget, out var capture ) ) return false;

		if ( !SameShape( gpu, capture.Color, target ) ) return false;
		if ( depthTarget is not null && !SameShape( gpu, capture.Depth, depthTarget ) )
		{
			if ( !warnedDepthCopy )
			{
				warnedDepthCopy = true;
				Log.Warning( $"Borealis.Gpu: a texture render's depth in a render block doesn't match the caller's {depthTarget.ImageFormat} target" );
			}
			return false;
		}

		CopyIntoEngine( gpu, capture.Color, target );
		if ( depthTarget is not null ) CopyIntoEngine( gpu, capture.Depth, depthTarget );

		viewData = ViewDataFor( capture.State, target );
		return true;
	}

	/// <summary>Whether a frame's texture and an engine texture's copy on the device can be copied between.</summary>
	static bool SameShape( BorealisGpuRenderBackend gpu, GpuTexture drawn, Texture engine )
	{
		if ( drawn is null ) return false;
		var (handle, _) = BackendDevice.Unwrap( drawn );
		if ( !handle.IsValid || MirrorContent.Gpu is not { } device ) return false;

		var from = device.Gpu.InfoOf( handle );
		var to = device.Gpu.InfoOf( gpu.TextureOf( engine ) );
		return from.Dimension == Vk.TextureDimension.Texture2D && to.Dimension == Vk.TextureDimension.Texture2D
			&& from.Layers == 1 && to.Layers == 1 && from.Depth == 1 && to.Depth == 1 && from.Mips == to.Mips
			&& from.Format == to.Format && from.Samples == to.Samples && from.Width == to.Width && from.Height == to.Height;
	}

	/// <summary>
	/// Copy mip 0 of <paramref name="drawn"/>, a frame's texture, into <paramref name="destination"/>'s copy on the device, in the
	/// block being recorded: lent to the engine's drawing for the copy, its layout handed back after.
	/// </summary>
	void CopyIntoEngine( BorealisGpuRenderBackend gpu, GpuTexture drawn, Texture destination )
	{
		var (handle, layout) = BackendDevice.Unwrap( drawn );

		var lent = Output.LentTexture ??= Texture.CreateRenderTarget().WithSize( 4, 4 ).WithFormat( ImageFormat.RGBA8888 ).Create( "Borealis.Gpu lent" );

		// The engine's copy holds it from here, so what the block draws after reads that
		destination.DrawnByView = false;
		gpu.Borrow( lent, handle, layout );
		try
		{
			gpu.CopyTexture( lent, destination, 0, 0, 0, 0 );
		}
		finally
		{
			BackendDevice.SetLayout( drawn, gpu.LayoutOf( lent ) );
			gpu.Release( lent );
		}
	}

	/// <summary>
	/// A bitmap render inside a render block: the camera as a child view into a matching texture, read back once the GPU has
	/// drawn it.
	/// </summary>
	void RenderBitmapInBlock( SceneCamera camera, Bitmap bitmap, Texture bitmapTarget, in ViewSetup setup )
	{
		if ( RenderCapture( camera, setup, bitmapTarget, null, out var capture, bitmap ) )
			ReadBack( capture.Color, bitmap );
	}

	/// <summary>Read mip 0 straight into the bitmap after the child view has finished.</summary>
	static unsafe void ReadBack( GpuTexture texture, Bitmap bitmap )
	{
		var (handle, layout) = BackendDevice.Unwrap( texture );
		if ( !handle.IsValid || MirrorContent.Gpu is not { } device ) return;

		var gpu = device.Gpu;
		var info = gpu.InfoOf( handle );
		var bytesPerPixel = info.Format switch
		{
			Vk.Format.RGBA8Unorm or Vk.Format.RGBA8Srgb => 4,
			Vk.Format.RGBA16Float => 8,
			_ => 0,
		};
		if ( bytesPerPixel != bitmap.BytesPerPixel || bitmap.Width != info.Width || bitmap.Height != info.Height ) return;

		var size = checked(info.Width * info.Height * bytesPerPixel);
		var readback = gpu.CreateBuffer( new Vk.BufferInfo { Size = size, Memory = Vk.MemoryLocation.Readback, Name = "Borealis.Gpu bitmap readback" } );
		try
		{
			var list = gpu.BeginCommandList( Vk.QueueType.Graphics, "Borealis.Gpu bitmap readback" );
			list.Barrier( Vk.TextureBarrier.Transition( handle, layout, Vk.ImageLayout.CopySource, Vk.PipelineStage.AllCommands, Vk.MemoryAccess.MemoryWrite, Vk.PipelineStage.Transfer, Vk.MemoryAccess.TransferRead ) );
			list.CopyTextureToBuffer( handle, 0, 0, readback );
			list.Barrier( Vk.TextureBarrier.Transition( handle, Vk.ImageLayout.CopySource, Vk.ImageLayout.ShaderRead, Vk.PipelineStage.Transfer, Vk.MemoryAccess.TransferRead, Vk.PipelineStage.AllCommands, Vk.MemoryAccess.MemoryRead ) );
			list.Barrier( new Vk.BufferBarrier { Buffer = readback, SourceStage = Vk.PipelineStage.Transfer, SourceAccess = Vk.MemoryAccess.TransferWrite, DestinationStage = Vk.PipelineStage.Host, DestinationAccess = Vk.MemoryAccess.HostRead } );
			using ( RenderSync.Readback( "a bitmap render" ) ) gpu.Wait( gpu.Submit( list ) );
			BackendDevice.SetLayout( texture, Vk.ImageLayout.ShaderRead );

			gpu.Map( readback )[..size].CopyTo( new Span<byte>( bitmap.GetPointer(), size ) );
		}
		finally
		{
			gpu.Destroy( readback );
		}
	}
}
