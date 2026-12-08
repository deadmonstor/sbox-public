/// <summary>
/// Outlined models: <see cref="Highlight"/> redraws them with CommandList.DrawRenderer. Three humans (cyan) stand still in
/// view. Three citizens (magenta) swap every <see cref="Interval"/> seconds between far away in view and close by just off
/// the left edge, where the camera doesn't draw them but the shadow views, lit from the left, still skin them at their near
/// LOD. Their redraw then takes the LOD the camera last drew them at, which no view posed this frame.
/// </summary>
public sealed class SkinLodRepro : Component
{
	[Property] public float Interval { get; set; } = 2;

	readonly List<(GameObject Mover, Vector3 InView, Vector3 OffScreen)> movers = new();
	readonly List<GameObject> labelled = new();
	TimeSince sinceSwap;
	bool offScreen;

	protected override void OnStart()
	{
		var camera = Scene.Camera;
		camera.WorldPosition = new Vector3( 0, 0, 90 );
		camera.WorldRotation = Rotation.From( 4, 0, 0 );
		camera.FieldOfView = 70;
		camera.GameObject.Components.GetOrCreate<Highlight>();

		// Low light from the left: casters off the left edge throw their shadows into the view, so its shadow views take them
		foreach ( var sun in Scene.GetAllComponents<DirectionalLight>() )
			sun.WorldRotation = Rotation.From( 35, -90, 0 );

		var ground = new GameObject( true, "Ground" );
		ground.WorldPosition = new Vector3( 250, 0, 0 );
		ground.WorldScale = 2;
		ground.AddComponent<ModelRenderer>().Model = Model.Load( "models/dev/plane.vmdl" );

		var human = Model.Load( "models/citizen_human/human.vmdl" );
		Spawn( human, "still 150", new Vector3( 150, -45, 0 ), Color.Cyan );
		Spawn( human, "still 400", new Vector3( 400, -160, 0 ), Color.Cyan );
		Spawn( human, "still 900", new Vector3( 900, -380, 0 ), Color.Cyan );

		var citizen = Model.Load( "models/citizen/citizen.vmdl" );
		AddMover( citizen, "mover A", new Vector3( 1500, 250, 0 ), Polar( 120, 52 ) );
		AddMover( citizen, "mover B", new Vector3( 2200, 600, 0 ), Polar( 200, 48 ) );
		AddMover( citizen, "mover C", new Vector3( 1100, 80, 0 ), Polar( 90, 65 ) );

		Log.Info( "[SkinLodRepro] Magenta citizens swap between far in view and just off the left edge; off screen, no magenta should show." );
	}

	static Vector3 Polar( float distance, float yaw ) => Rotation.FromYaw( yaw ).Forward * distance;

	GameObject Spawn( Model model, string name, Vector3 position, Color color )
	{
		var go = new GameObject( true, name );
		go.WorldPosition = position;
		go.WorldRotation = Rotation.FromYaw( 180 );
		go.AddComponent<SkinnedModelRenderer>().Model = model;

		var outline = go.AddComponent<HighlightOutline>();
		outline.Color = color;
		outline.ObscuredColor = color;
		outline.InsideColor = color.WithAlpha( 0.5f );
		outline.InsideObscuredColor = outline.InsideColor;
		outline.Width = 1;

		labelled.Add( go );
		return go;
	}

	void AddMover( Model model, string name, Vector3 inView, Vector3 offScreen )
	{
		movers.Add( (Spawn( model, name, inView, Color.Magenta ), inView, offScreen) );
	}

	protected override void OnUpdate()
	{
		if ( sinceSwap > Interval )
		{
			sinceSwap = 0;
			offScreen = !offScreen;
			foreach ( var (mover, inView, off) in movers )
				mover.WorldPosition = offScreen ? off : inView;
		}

		DebugOverlay.ScreenText( new Vector2( 24, 24 ), offScreen ? "Citizens OFF SCREEN: no magenta should show" : "Citizens in view (far)", 22, TextFlag.LeftTop, offScreen ? Color.Yellow : Color.White );
		foreach ( var go in labelled )
			DebugOverlay.Text( go.WorldPosition + Vector3.Up * 84, go.Name, 14, overlay: true );
	}
}
