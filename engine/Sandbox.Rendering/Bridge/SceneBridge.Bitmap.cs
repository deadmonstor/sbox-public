namespace Sandbox.Rendering.Bridge;

/// <summary>
/// Renders to bitmaps on Borealis.Gpu: thumbnails, icons, map previews, game code's
/// <c>SceneUtility.RenderGameObjectToBitmap</c>.
/// </summary>
internal sealed partial class SceneBridge
{
	/// <summary>
	/// A bitmap render on the device, as native's (<c>CCameraRenderer::RenderToBitmap</c>): the camera rendered as a texture
	/// render (<see cref="RenderIntoTexture"/>) into a target matching the bitmap's size and format, unflipped, then read back and written
	/// into the bitmap, waiting for the GPU as native does. What it draws loads before it renders, as native's does, rather
	/// than asynchronously as the game window's models do. Inside a render block it renders as a child view does, without the
	/// camera's stages (<see cref="RenderBitmapInBlock"/>).
	/// </summary>
	public unsafe void RenderToBitmap( SceneCamera camera, Bitmap bitmap, in ViewSetup setup )
	{
		if ( !bitmap.IsValid() || Gpu is not { } gpu ) return;

		var size = bitmap.Size;
		if ( size.x < 1 || size.y < 1 || bitmap.BytesPerPixel is not (4 or 8) ) return;

		if ( !Graphics.IsActive ) camera.OnPreRender( size );

		var output = Output;
		var bitmapTarget = output.BitmapTarget;
		var format = bitmap.BytesPerPixel == 8 ? ImageFormat.RGBA16161616F : ImageFormat.RGBA8888;
		if ( bitmapTarget is null || bitmapTarget.Width != size.x || bitmapTarget.Height != size.y || bitmapTarget.ImageFormat != format )
		{
			bitmapTarget?.Dispose();
			output.BitmapTarget = bitmapTarget = Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( format ).Create( "Borealis.Gpu bitmap" );
		}

		// A bitmap is never flipped (native's RenderPixels clears the flips)
		var view = setup;
		view.FlipX = null;
		view.FlipY = null;

		// Native loads what it draws before it renders, and so does this render: what a bitmap shows is usually new to the device
		var device = MirrorContent.Gpu;
		var async = device?.AsyncModels ?? false;
		if ( device is not null ) device.AsyncModels = false;
		try
		{
			if ( Graphics.IsActive )
			{
				RenderBitmapInBlock( camera, bitmap, bitmapTarget, view );
				return;
			}

			if ( !RenderIntoTexture( gpu, camera, bitmapTarget, size, view, out _, bitmap ) ) return;
		}
		finally
		{
			if ( device is not null ) device.AsyncModels = async;
		}

		bitmapTarget.GetPixels( (0, 0, size.x, size.y), 0, 0, new Span<byte>( bitmap.GetPointer(), checked(size.x * size.y * bitmap.BytesPerPixel) ), format );
	}
}
