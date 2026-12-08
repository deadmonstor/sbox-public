using Sandbox.Rendering;
using Sandbox.UI;

// HudPainter is obsolete but still the shortest way to put a texture on screen. Tile C (control) proves
// this display path works; the once-a-second readback is the actual verdict either way.
#pragma warning disable CS0618

namespace PanelRenderTarget;

/// <summary>
/// Draws into three small render targets every frame, three different ways, then shows them side by
/// side on the camera's HUD and reads their centre pixel back once a second (wiping them after, so each
/// readback only shows what the last second wrote).
///
/// <list type="bullet">
/// <item><b>A</b>: a game <see cref="SceneCustomObject"/>: <c>Graphics.RenderTarget = RenderTarget.From( tex )</c>,
///   <c>Graphics.Clear( red )</c>. Expected solid red.</item>
/// <item><b>B</b>: the same object and pattern, then a <c>RootPanel { RenderedManually = true }</c>'s
///   <c>RenderManual()</c> (the documented "render UI to a texture" route). Expected a blue panel with text over red.</item>
/// <item><b>C</b>: control. A camera <see cref="CommandList"/>: <c>SetRenderTarget</c> + <c>Clear( green )</c>.
///   Expected solid green.</item>
/// </list>
///
/// On 26.12.07 (Borealis.Vulkan) RenderSceneObject runs twice a frame for the one camera, and only what
/// the SECOND call draws is ever replayed. A capture that draws once a frame (repro_draw_call 0, the
/// default) therefore loses everything: A and B stay transparent black while C is green.
/// <c>repro_draw_call 1</c> or <c>-1</c> (every call) makes A and B appear.
/// </summary>
public sealed class RenderTargetRepro : Component
{
	const int Size = 256;

	Texture _texA, _texB, _texC;
	RootPanel _root;
	Capture _capture;
	CommandList _control;
	CameraComponent _controlCamera;

	/// <summary>
	/// Times the capture ran, to show it isn't culled or skipped. Under Borealis the game's drawing is
	/// recorded on the main thread and replayed later, so this counts recordings.
	/// </summary>
	static int _captureCalls;

	/// <summary>
	/// -1: draw on every RenderSceneObject call. N: draw only on the N-th call of the frame. 0 is the
	/// usual "capture once a frame" guard for a screen-space capture that every view would otherwise repeat.
	/// </summary>
	[ConVar( "repro_draw_call" )]
	public static int DrawCall { get; set; } = 0;

	ulong _viewsFrame;
	readonly List<string> _views = new();
	string _lastFrameViews = "";

	TimeSince _sinceReadback;
	string _status = "waiting for first readback...";

	/// <summary>A named subclass, as in real code; RenderOverride behaves the same.</summary>
	sealed class Capture : SceneCustomObject
	{
		readonly RenderTargetRepro _owner;

		public Capture( SceneWorld world, RenderTargetRepro owner ) : base( world )
		{
			_owner = owner;
		}

		public override void RenderSceneObject() => _owner?.Draw();
	}

	protected override void OnEnabled()
	{
		_texA = MakeTarget( "__repro_a" );
		_texB = MakeTarget( "__repro_b" );
		_texC = MakeTarget( "__repro_c" );

		_root = new RootPanel { RenderedManually = true };
		var box = _root.AddChild<Panel>();
		box.Style.Set( "position: absolute; left: 16px; top: 16px; width: 224px; height: 224px; background-color: #2050ff; justify-content: center; align-items: center;" );
		var label = box.AddChild<Label>();
		label.Text = "RootPanel";
		label.Style.Set( "font-size: 32px; color: white;" );

		_capture = new Capture( Scene.SceneWorld, this );

		_control = new CommandList( "RenderTargetRepro control" );
		_control.SetRenderTarget( RenderTarget.From( _texC ) );
		_control.Clear( Color.Green, true, false, false );
		_control.ClearRenderTarget();
	}

	protected override void OnDisabled()
	{
		_controlCamera?.RemoveCommandList( _control );
		_controlCamera = null;
		_control = null;

		_capture?.Delete();
		_capture = null;

		_root?.Delete();
		_root = null;

		_texA?.Dispose();
		_texB?.Dispose();
		_texC?.Dispose();
		_texA = _texB = _texC = null;
	}

	static Texture MakeTarget( string name ) => Texture.CreateRenderTarget()
		.WithSize( Size, Size )
		.WithFormat( ImageFormat.RGBA8888 )
		.Create( name );

	/// <summary>Runs inside the custom object's render, which is the render block RenderManual asserts on.</summary>
	void Draw()
	{
		_captureCalls++;

		// Which views draw us this frame: their viewport size, as the recording sees it
		if ( _viewsFrame != Application.FrameCount )
		{
			_lastFrameViews = _views.Count > 0 ? string.Join( ", ", _views ) : _lastFrameViews;
			_views.Clear();
			_viewsFrame = Application.FrameCount;
		}
		_views.Add( $"{Graphics.Viewport.Width}x{Graphics.Viewport.Height}" );

		// A real "render this UI to a texture once a frame" capture draws on the first call only
		if ( DrawCall >= 0 && _views.Count - 1 != DrawCall )
			return;

		var oldTarget = Graphics.RenderTarget;

		// A: a plain clear into our own target
		Graphics.RenderTarget = RenderTarget.From( _texA );
		Graphics.Clear( Color.Red, true, false, false );

		// B: clear, then the manually rendered panel
		Graphics.RenderTarget = RenderTarget.From( _texB );
		Graphics.Clear( Color.Red, true, false, false );
		_root.RenderManual();

		Graphics.RenderTarget = oldTarget;
	}

	protected override void OnUpdate()
	{
		var camera = Scene.Camera;
		if ( camera is null || _texA is null )
			return;

		// Added here rather than in OnEnabled: the camera may not be enabled yet when we are
		if ( _controlCamera != camera )
		{
			_controlCamera?.RemoveCommandList( _control );
			camera.AddCommandList( _control, Stage.AfterOpaque );
			_controlCamera = camera;
		}

		var hud = camera.Hud;

		DrawTile( hud, 0, _texA, "A: SceneCustomObject\nRenderTarget + Clear(red)\nexpect RED" );
		DrawTile( hud, 1, _texB, "B: SceneCustomObject\n+ RootPanel.RenderManual\nexpect BLUE PANEL on red" );
		DrawTile( hud, 2, _texC, "C: camera CommandList\nSetRenderTarget + Clear(green)\nexpect GREEN (control)" );

		hud.DrawText( _status, 18, Color.White, new Vector2( 40, 40 + Size + 90 ) );

		if ( _sinceReadback < 1 )
			return;

		_sinceReadback = 0;

		var a = Centre( _texA );
		var b = Centre( _texB );
		var c = Centre( _texC );

		// Wipe all three, so the next readback only shows what was written during the next second
		_texA.Clear( Color.Transparent );
		_texB.Clear( Color.Transparent );
		_texC.Clear( Color.Transparent );

		_status = $"repro_draw_call: {DrawCall}   capture calls: {_captureCalls}\nviews last frame: {_lastFrameViews}\nA centre = {a}\nB centre = {b}\nC centre = {c}";

		var broken = a.a == 0 || b.a == 0;
		var line = $"[RenderTargetRepro] repro_draw_call={DrawCall} calls={_captureCalls} views=[{_lastFrameViews}] A={a} B={b} C={c}";
		if ( broken ) Log.Warning( line + "  <- A/B empty: SceneCustomObject render-target writes were lost" );
		else Log.Info( line + "  OK" );
	}

	static Color32 Centre( Texture texture ) => texture.GetPixels()[(Size / 2) * Size + Size / 2];

	void DrawTile( HudPainter hud, int index, Texture texture, string caption )
	{
		var x = 40 + index * (Size + 40);
		var rect = new Rect( x, 40, Size, Size );

		// Magenta frame, so an empty (transparent) target is still visibly "there"
		hud.DrawRect( rect.Grow( 3 ), Color.Magenta );
		hud.DrawRect( rect, Color.Black );
		hud.DrawTexture( texture, rect );
		hud.DrawText( caption, 14, Color.White, new Vector2( x, 40 + Size + 10 ) );
	}
}
