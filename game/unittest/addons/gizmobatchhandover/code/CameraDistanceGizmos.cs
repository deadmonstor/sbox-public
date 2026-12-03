using Sandbox;

/// <summary>
/// A grid of gizmos whose shape, colour and detail follow the editor camera's distance, so the editor's gizmo batches
/// change primitive type and vertex count every frame the camera moves.
/// </summary>
public sealed class CameraDistanceGizmos : Component
{
	[Property] public int Columns { get; set; } = 16;
	[Property] public float Spacing { get; set; } = 96.0f;
	[Property] public float BandSize { get; set; } = 48.0f;

	/// <summary>
	/// Near-invisible boxes around the camera, each covering the whole view: raise it until the frame rate drops, so the GPU
	/// holds the render thread back and its drawing overlaps the editor's next gizmo frame (a heavy map does this by itself).
	/// </summary>
	[Property, Range( 0, 2000 )] public int OverdrawLayers { get; set; } = 0;

	static readonly Color[] BandColors = [Color.Yellow, Color.Red, Color.Cyan, Color.White];

	protected override void DrawGizmos()
	{
		var camera = Gizmo.CameraTransform.Position;

		if ( OverdrawLayers > 0 )
		{
			var local = WorldTransform.PointToLocal( camera );
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.002f );
			for ( var i = 0; i < OverdrawLayers; i++ ) Gizmo.Draw.SolidBox( BBox.FromPositionAndSize( local, 200.0f + i ) );
			Gizmo.Draw.IgnoreDepth = false;
		}

		for ( var x = 0; x < Columns; x++ )
		{
			for ( var y = 0; y < Columns; y++ )
			{
				var center = new Vector3( x * Spacing, y * Spacing, 0 );
				var band = (int)(camera.Distance( WorldTransform.PointToWorld( center ) ) / BandSize) % BandColors.Length;
				var apex = center + Vector3.Up * 64.0f;
				var segments = 6 + band * 4;

				Gizmo.Draw.Color = BandColors[band];

				if ( band % 2 == 0 )
				{
					// Light-cone style lines that all meet at the apex
					Gizmo.Draw.LineCircle( center, 32.0f, sections: segments );
					for ( var i = 0; i < segments; i++ )
					{
						Gizmo.Draw.Line( apex, center + Rotation.FromYaw( i * 360.0f / segments ).Forward * 32.0f );
					}
				}
				else
				{
					Gizmo.Draw.SolidCone( center, apex - center, 32.0f, segments );
				}
			}
		}
	}
}
