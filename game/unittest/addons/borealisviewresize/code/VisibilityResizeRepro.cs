using Sandbox;

public sealed class VisibilityResizeRepro : Component
{
	[Property, Range( 1, 1024 )] public int SizeA { get; set; } = 725;
	[Property, Range( 1, 1024 )] public int SizeB { get; set; } = 966;

	Texture target;
	CameraComponent capture;

	protected override void OnEnabled()
	{
		target = Texture.CreateRenderTarget( "View resize", ImageFormat.RGBA8888, new Vector2( 1024, 1024 ) );
		var holder = new GameObject( GameObject, false, "Capture" );
		capture = holder.Components.Create<CameraComponent>();
		capture.IsMainCamera = false;
		capture.BackgroundColor = Color.Red;
		capture.FieldOfView = 70;
		capture.RenderTarget = target;
		capture.CustomSize = new Vector2( SizeA, SizeA );
		holder.Enabled = true;
	}

	protected override void OnUpdate()
	{
		var size = Time.Now % 1 < 0.5f ? SizeA : SizeB;
		capture.CustomSize = new Vector2( size, size );

		// Only show the part of the texture shared by both viewports.
		using var hud = Scene.Camera.BeginHud();
		hud.Clip( new Rect( 0, 0, 256, 256 ) );
		hud.Texture( target, new Rect( 0, 0, 512, 512 ) );
	}

	protected override void OnDisabled()
	{
		capture?.GameObject.Destroy();
		target?.Dispose();
	}
}
